using SIL.Motif.Host;
using SIL.LCModel;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Lets the reads of one command that name the same published Baseline file share a single private copy and load of it,
/// instead of each copying and loading the project again. The scope owns the copy and releases it when the command ends.
/// </summary>
public sealed class BaselineReadScope : IDisposable
{
    private static readonly AsyncLocal<BaselineReadScope?> CurrentScope = new();
    private readonly BaselineReadScope? _outer;
    private readonly object _gate = new();
    private BaselineReadCache? _cache;
    private string? _path;
    private string? _releasedPath;
    private bool _disposed;

    private BaselineReadScope(BaselineReadScope? outer) => _outer = outer;

    /// <summary>Starts sharing for the calling context; a scope already open there is kept and this one defers to it.</summary>
    public static BaselineReadScope Begin()
    {
        var scope = new BaselineReadScope(CurrentScope.Value);
        CurrentScope.Value = scope._outer ?? scope;
        return scope;
    }

    /// <summary>
    /// Reads the Baseline file through the open scope when there is one, otherwise through a copy of its own that the
    /// lease releases. A scope holds one Baseline: a read of another file replaces its copy.
    /// </summary>
    public static BaselineReadLease Open(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        if (CurrentScope.Value is not { } scope) return new BaselineReadLease(BaselineReadCache.Open(fwDataPath), owned: true);
        return scope.Lease(fwDataPath);
    }

    private BaselineReadLease Lease(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
        lock (_gate)
        {
            if (_cache is null || !string.Equals(_path, full, HostPaths.Comparison))
            {
                _cache?.Dispose();
                _cache = null;
                _cache = BaselineReadCache.Open(fwDataPath);
                _path = full;
            }
            _releasedPath = null;
            return new BaselineReadLease(_cache, owned: false);
        }
    }

    /// <summary>Borrows the active scope's already-loaded cache for <paramref name="fwDataPath"/> without opening a new one.</summary>
    internal static BaselineReadLease? TryBorrowActive(string fwDataPath)
    {
        if (string.IsNullOrWhiteSpace(fwDataPath) || CurrentScope.Value is not { } scope) return null;
        var full = MachineScope.FullPath(fwDataPath);
        lock (scope._gate)
        {
            return scope._cache is { } cache && string.Equals(scope._path, full, HostPaths.Comparison)
                ? new BaselineReadLease(cache, owned: false)
                : null;
        }
    }

    /// <summary>
    /// Reopens <paramref name="fwDataPath"/> into the active scope when it was the file that
    /// <see cref="ReleaseActiveCache"/> previously released (for example across a parser slot wait),
    /// so the caller that follows reuses it instead of loading the Baseline again.
    /// </summary>
    internal static BaselineReadLease? TryReopenReleased(string fwDataPath, Func<string, bool> verifySource)
    {
        if (string.IsNullOrWhiteSpace(fwDataPath) || CurrentScope.Value is not { } scope) return null;
        var full = MachineScope.FullPath(fwDataPath);
        lock (scope._gate)
        {
            if (scope._cache is not null || !string.Equals(scope._releasedPath, full, HostPaths.Comparison))
                return null;
        }
        if (!verifySource(fwDataPath)) return null;
        lock (scope._gate)
        {
            if (scope._cache is not null || !string.Equals(scope._releasedPath, full, HostPaths.Comparison))
                return null;
            scope._cache = BaselineReadCache.Open(fwDataPath);
            scope._path = full;
            scope._releasedPath = null;
            return new BaselineReadLease(scope._cache, owned: false);
        }
    }

    /// <summary>Releases any cached project copy held by the active scope so a later stage does not hold two caches at once.</summary>
    internal static void ReleaseActiveCache()
    {
        if (CurrentScope.Value is not { } scope) return;
        BaselineReadCache? toDispose;
        lock (scope._gate)
        {
            toDispose = scope._cache;
            if (scope._path is not null) scope._releasedPath = scope._path;
            scope._cache = null;
            scope._path = null;
        }
        toDispose?.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_outer is not null) return;
        CurrentScope.Value = null;
        BaselineReadCache? toDispose;
        lock (_gate)
        {
            toDispose = _cache;
            _cache = null;
            _path = null;
            _releasedPath = null;
        }
        toDispose?.Dispose();
    }
}

/// <summary>One read of a Baseline: the cache to read, and a release that frees only what this read opened.</summary>
public sealed class BaselineReadLease : IDisposable
{
    private readonly BaselineReadCache _reader;
    private readonly bool _owned;

    internal BaselineReadLease(BaselineReadCache reader, bool owned)
    {
        _reader = reader;
        _owned = owned;
    }

    /// <summary>The cache to read; callers project values and never save it.</summary>
    public LcmCache Cache => _reader.Cache;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_owned) _reader.Dispose();
    }
}
