using SIL.Motif.Host;
using System.Collections.Concurrent;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>
/// Remembers the streamed digest of large files that a job reads again and again, such as the parser executable
/// and a frozen project file. An entry is trusted only while the file's full path, length and last-write time all
/// match, so a replaced file is hashed afresh; <see cref="Fresh"/> never consults the memory.
/// </summary>
internal sealed class FileDigestCache
{
    private readonly Func<string, string> _hash;
    private readonly Func<string, string> _sourceHash;
    private readonly ConcurrentDictionary<(string Path, long Length, long WriteTicks), string> _known = new();
    private readonly Dictionary<string, string> _knownSources = new();
    private readonly Queue<string> _sourceOrder = new();
    private readonly object _sourceGate = new();

    /// <summary>The most project-source digests remembered; the oldest is forgotten first.</summary>
    internal const int SourceCapacity = 64;

    internal int RememberedSources { get { lock (_sourceGate) return _knownSources.Count; } }

    /// <summary>Creates a cache that digests with <see cref="BatchInvocationEvidence.DigestFile"/> unless told otherwise.</summary>
    /// <param name="hash">The streamed hasher, returning a <c>sha256:</c> digest; tests substitute a counting one.</param>
    /// <param name="sourceHash">The project-source hasher, <see cref="BatchInvocationEvidence.DigestSource"/> unless told otherwise.</param>
    public FileDigestCache(Func<string, string>? hash = null, Func<string, string>? sourceHash = null)
    {
        _hash = hash ?? BatchInvocationEvidence.DigestFile;
        _sourceHash = sourceHash ?? BatchInvocationEvidence.DigestSource;
    }

    /// <summary>The process-wide cache the product uses.</summary>
    public static FileDigestCache Shared { get; } = new();

    /// <summary>The digest of the file, reusing an earlier digest of the same unchanged file.</summary>
    /// <param name="path">The file to digest.</param>
    public string Of(string path)
    {
        var info = new FileInfo(MachineScope.FullPath(path));
        if (!info.Exists) throw new FileNotFoundException("The file to digest does not exist.", info.FullName);
        var key = (info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        if (_known.TryGetValue(key, out var known)) return known;
        var digest = _hash(info.FullName);
        _known[key] = digest;
        return digest;
    }

    /// <summary>The digest of the file's bytes as they are now, read through and never remembered.</summary>
    /// <param name="path">The file to digest.</param>
    public string Fresh(string path) => _hash(path);

    /// <summary>The source identity of a project file: its bytes and its writing-system LDML, reused while all are unchanged.</summary>
    /// <param name="path">The .fwdata file.</param>
    public string OfSource(string path)
    {
        var info = new FileInfo(MachineScope.FullPath(path));
        if (!info.Exists) throw new FileNotFoundException("The file to digest does not exist.", info.FullName);
        var key = new System.Text.StringBuilder()
            .Append(info.FullName).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
        var store = Path.Combine(info.DirectoryName!, "WritingSystemStore");
        if (Directory.Exists(store))
            foreach (var file in Directory.GetFiles(store, "*.ldml").Order(StringComparer.Ordinal))
            {
                var ldml = new FileInfo(file);
                key.Append('|').Append(ldml.Name).Append(':').Append(ldml.Length).Append(':').Append(ldml.LastWriteTimeUtc.Ticks);
            }
        var cacheKey = key.ToString();
        lock (_sourceGate)
            if (_knownSources.TryGetValue(cacheKey, out var known)) return known;
        var digest = _sourceHash(info.FullName);
        lock (_sourceGate)
        {
            if (_knownSources.TryAdd(cacheKey, digest))
            {
                _sourceOrder.Enqueue(cacheKey);
                while (_knownSources.Count > SourceCapacity) _knownSources.Remove(_sourceOrder.Dequeue());
            }
        }
        return digest;
    }
}
