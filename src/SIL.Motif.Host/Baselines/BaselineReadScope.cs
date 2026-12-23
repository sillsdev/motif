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
    private SharedBaselineRead? _shared;
    private string? _path;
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
        if (CurrentScope.Value is not { } scope)
        {
            var alone = new SharedBaselineRead(BaselineReadCache.Open(fwDataPath));
            var only = new BaselineReadLease(alone);
            alone.Retire();
            return only;
        }
        return scope.Lease(fwDataPath);
    }

    private BaselineReadLease Lease(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
        if (_shared is null || !string.Equals(_path, full, HostPaths.Comparison))
        {
            Drop();
            _shared = new SharedBaselineRead(BaselineReadCache.Open(fwDataPath));
            _path = full;
        }
        return new BaselineReadLease(_shared);
    }

    /// <summary>
    /// Lets go of the copy the active scope holds, so a later read of another file does not hold two at once. A read
    /// still in use keeps the copy until it ends.
    /// </summary>
    internal static void ReleaseActiveCache() => CurrentScope.Value?.Drop();

    private void Drop()
    {
        _shared?.Retire();
        _shared = null;
        _path = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_outer is not null) return;
        CurrentScope.Value = null;
        Drop();
    }
}

// Disposed once the scope has retired it and every lease is back.
internal sealed class SharedBaselineRead(BaselineReadCache reader)
{
    private int _leases;
    private bool _retired;

    internal BaselineReadCache Reader => reader;

    internal void Take() => _leases++;

    internal void Return()
    {
        _leases--;
        DisposeIfUnheld();
    }

    internal void Retire()
    {
        _retired = true;
        DisposeIfUnheld();
    }

    private void DisposeIfUnheld()
    {
        if (_retired && _leases == 0) reader.Dispose();
    }
}

/// <summary>One read of a Baseline: the cache to read, held until the lease is disposed.</summary>
public sealed class BaselineReadLease : IDisposable
{
    private readonly SharedBaselineRead _shared;
    private bool _returned;

    internal BaselineReadLease(SharedBaselineRead shared)
    {
        _shared = shared;
        shared.Take();
    }

    /// <summary>The cache to read; callers project values and never save it.</summary>
    public LcmCache Cache => _shared.Reader.Cache;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_returned) return;
        _returned = true;
        _shared.Return();
    }
}
