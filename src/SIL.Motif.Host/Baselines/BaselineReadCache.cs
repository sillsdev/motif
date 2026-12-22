using SIL.Motif.Host;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.Baselines;

/// <summary>Owns a private file-backed Baseline copy for one read, including its disposable cache and files.</summary>
public sealed class BaselineReadCache : IDisposable
{
    private readonly ScratchFolder _folder;
    private int _disposed;

    private BaselineReadCache(ScratchFolder folder, LcmCache cache)
    {
        _folder = folder;
        Cache = cache;
    }

    /// <summary>The privately owned cache; callers project values and never save it.</summary>
    public LcmCache Cache { get; }

    /// <summary>Copies the captured project and writing systems before opening an independent reader.</summary>
    public static BaselineReadCache Open(string fwDataPath) =>
        Open(fwDataPath, coordinateProjectFile: false, CancellationToken.None);

    /// <summary>Coordinates the live project file copy with Motif's LibLCM startup.</summary>
    internal static BaselineReadCache OpenWithCoordinatedCopy(string fwDataPath, CancellationToken cancellationToken) =>
        Open(fwDataPath, coordinateProjectFile: true, cancellationToken);

    private static BaselineReadCache Open(string fwDataPath, bool coordinateProjectFile,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        using var baselineLease = PanGloss.AssessmentRunLock.AcquireForBaseline(fwDataPath, cancellationToken);
        if (baselineLease is not null && !File.Exists(fwDataPath)) throw new BaselineFolderMissingException(fwDataPath);
        var folder = ScratchCopies.Lend("baseline-read", fwDataPath);
        try
        {
            return new BaselineReadCache(folder, new ScratchCacheFactory().CreateFromFileCopy(
                fwDataPath, folder.Path, coordinateProjectFile, cancellationToken));
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    /// <summary>Releases LibLCM ownership before deleting this instance's private project files.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Cache.Dispose(); }
        finally { _folder.Dispose(); }
    }
}
