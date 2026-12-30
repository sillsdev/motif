using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>
/// Memoizes streaming SHA-256 digests of unchanged files (and composite project source digests)
/// within one <see cref="Start"/> scope (such as a single Apply lease), so a large <c>.fwdata</c>
/// is not hashed repeatedly inside one command. Outside a scope every call hashes directly.
/// </summary>
internal sealed class FileDigestMemo : IDisposable
{
    private readonly record struct FileStampKey(string FullPath, long Length, long LastWriteUtcTicks);

    private static readonly AsyncLocal<FileDigestMemo?> Ambient = new();
    private readonly FileDigestMemo? _previous;
    private readonly ConcurrentDictionary<FileStampKey, byte[]> _fileHashes = new(FileStampKeyComparer.Instance);
    private readonly ConcurrentDictionary<string, string> _sourceDigests = new(StringComparer.Ordinal);
    private int _disposed;

    private FileDigestMemo(FileDigestMemo? previous) => _previous = previous;

    internal static FileDigestMemo? Current => Ambient.Value;

    internal static FileDigestMemo Start()
    {
        var memo = new FileDigestMemo(Ambient.Value);
        Ambient.Value = memo;
        return memo;
    }

    internal static void Invalidate(string path)
    {
        if (Ambient.Value is not { } memo) return;
        string full;
        try { full = MachineScope.FullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException) { return; }
        var store = Path.GetDirectoryName(full) is { } directory
            ? Path.Combine(directory, "WritingSystemStore")
            : null;
        foreach (var key in memo._fileHashes.Keys)
        {
            if (string.Equals(key.FullPath, full, HostPaths.Comparison) ||
                (store is not null &&
                 string.Equals(Path.GetDirectoryName(key.FullPath), store, HostPaths.Comparison) &&
                 string.Equals(Path.GetExtension(key.FullPath), ".ldml", HostPaths.Comparison)))
                memo._fileHashes.TryRemove(key, out _);
        }
        memo._sourceDigests.Clear();
    }

    internal static byte[] HashFileBytes(string path, FileShare share = FileShare.Read,
        int bufferSize = 128 * 1024, FileOptions options = FileOptions.SequentialScan,
        Action? fileOpened = null)
    {
        if (Ambient.Value is not { } memo || fileOpened is not null)
        {
            using var stream = LinkedFiles.OpenRead(path, share, bufferSize, options);
            fileOpened?.Invoke();
            return SHA256.HashData(stream);
        }

        string? full = null;
        FileStampKey? before = null;
        try
        {
            full = MachineScope.FullPath(path);
            before = Stamp(full);
            if (before is { } key && memo._fileHashes.TryGetValue(key, out var cached))
                return cached;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Fall through to open normally so the caller observes the expected exception.
        }

        byte[] hash;
        using (var stream = LinkedFiles.OpenRead(path, share, bufferSize, options))
            hash = SHA256.HashData(stream);

        if (full is not null && before is { } b)
        {
            try
            {
                if (Stamp(full) is { } after && FileStampKeyComparer.Instance.Equals(b, after))
                    memo._fileHashes[b] = hash;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return hash;
    }

    internal static string GetOrComputeSourceDigest(string fwDataPath, Func<string> compute)
    {
        if (Ambient.Value is not { } memo) return compute();
        var beforeKey = TrySourceStampKey(fwDataPath);
        if (beforeKey is not null && memo._sourceDigests.TryGetValue(beforeKey, out var cached))
            return cached;
        var digest = compute();
        if (beforeKey is not null && string.Equals(beforeKey, TrySourceStampKey(fwDataPath), StringComparison.Ordinal))
            memo._sourceDigests[beforeKey] = digest;
        return digest;
    }

    private static FileStampKey? Stamp(string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists) return null;
        return new FileStampKey(fullPath, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private static string? TrySourceStampKey(string fwDataPath)
    {
        try
        {
            var full = MachineScope.FullPath(fwDataPath);
            var main = new FileInfo(full);
            if (!main.Exists) return null;
            var parts = new List<string>
            {
                string.Create(CultureInfo.InvariantCulture, $"{full}|{main.Length}|{main.LastWriteTimeUtc.Ticks}"),
            };
            var store = Path.Combine(Path.GetDirectoryName(full)!, "WritingSystemStore");
            if (Directory.Exists(store))
            {
                foreach (var file in Directory.EnumerateFiles(store, "*.ldml", SearchOption.TopDirectoryOnly)
                             .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal))
                {
                    var info = new FileInfo(file);
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(file)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"));
                }
            }
            return string.Join('\n', parts);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Ambient.Value = _previous;
    }

    private sealed class FileStampKeyComparer : IEqualityComparer<FileStampKey>
    {
        internal static readonly FileStampKeyComparer Instance = new();
        private static readonly StringComparer PathComparer = HostPaths.Comparer;

        public bool Equals(FileStampKey x, FileStampKey y) =>
            x.Length == y.Length &&
            x.LastWriteUtcTicks == y.LastWriteUtcTicks &&
            PathComparer.Equals(x.FullPath, y.FullPath);

        public int GetHashCode(FileStampKey obj) =>
            HashCode.Combine(PathComparer.GetHashCode(obj.FullPath), obj.Length, obj.LastWriteUtcTicks);
    }
}
