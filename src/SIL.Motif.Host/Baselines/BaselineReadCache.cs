using SIL.Motif.Host;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Owns a private staging folder for one read, including its disposable cache and files. A published Baseline's
/// project file is hard-linked there, never copied; any other project is copied.
/// </summary>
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

    /// <summary>
    /// Stages the project and its writing systems before opening an independent reader. A published Baseline's reader
    /// cannot be saved.
    /// </summary>
    /// <exception cref="BaselineStagingException">A published Baseline could not be hard-linked.</exception>
    public static BaselineReadCache Open(string fwDataPath) =>
        Open(fwDataPath, coordinateProjectFile: false, CancellationToken.None);

    /// <summary><see cref="Open(string)"/> with the link step replaced, returning 0 or the OS error code.</summary>
    internal static BaselineReadCache Open(string fwDataPath, Func<string, string, int> hardLink) =>
        Open(fwDataPath, coordinateProjectFile: false, CancellationToken.None, hardLink);

    /// <summary>Coordinates the live project file copy with Motif's LibLCM startup.</summary>
    internal static BaselineReadCache OpenWithCoordinatedCopy(string fwDataPath, CancellationToken cancellationToken) =>
        Open(fwDataPath, coordinateProjectFile: true, cancellationToken);

    private static BaselineReadCache Open(string fwDataPath, bool coordinateProjectFile,
        CancellationToken cancellationToken, Func<string, string, int>? hardLink = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        using var baselineLease = PanGloss.AssessmentRunLock.AcquireForBaseline(fwDataPath, cancellationToken);
        if (baselineLease is not null && !File.Exists(fwDataPath)) throw new BaselineFolderMissingException(fwDataPath);
        // A live project is never linked: the load would hold FieldWorks' own file.
        if (!coordinateProjectFile && ImmutableSources.IsPublishedBaseline(fwDataPath)) return Linked(fwDataPath, hardLink);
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

    private static BaselineReadCache Linked(string fwDataPath, Func<string, string, int>? hardLink)
    {
        var published = Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!;
        var staging = ScratchCopies.LendWithin(
            BaselineScratchFactory.StagingRootFor(Path.GetDirectoryName(published)!), "baseline-read");
        try
        {
            var loader = new FwDataProjectLoader();
            var factory = hardLink is null
                ? new BaselineScratchFactory(loader)
                : new BaselineScratchFactory(loader, hardLink);
            // Left unmarked: a linked read has nothing to save.
            return new BaselineReadCache(staging,
                loader.LoadScratchCache(factory.Stage(published, fwDataPath, staging.Path)));
        }
        catch (SIL.Motif.Projection.ProjectWritingSystemsUnavailableException exception)
        {
            staging.Dispose();
            throw exception.ForProject(fwDataPath);
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    /// <summary>Releases LibLCM ownership before deleting this instance's private staging folder.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Cache.Dispose(); }
        finally { _folder.Dispose(); }
    }
}
