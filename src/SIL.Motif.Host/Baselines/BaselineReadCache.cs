using SIL.Motif.Host;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Owns a private staging folder for one read, including its disposable cache and files. A published Baseline, or a
/// project Motif has finished writing, is hard-linked there, never copied; any other project is copied.
/// </summary>
public sealed class BaselineReadCache : IDisposable
{
    private readonly ScratchFolder _folder;
    private int _disposed;

    /// <summary>Told of each project load, so a test can count them.</summary>
    internal static readonly AsyncLocal<Action?> LoadedForTests = new();

    private BaselineReadCache(ScratchFolder folder, LcmCache cache)
    {
        LoadedForTests.Value?.Invoke();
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

    /// <summary>
    /// Reads, through a link staged under <paramref name="stagingRoot"/>, a project Motif saved and will not write
    /// again. The reader cannot be saved.
    /// </summary>
    /// <exception cref="BaselineStagingException">The project could not be hard-linked.</exception>
    internal static BaselineReadCache OpenFinished(string fwDataPath, string stagingRoot,
        Func<string, string, int>? hardLink = null) => Linked(fwDataPath, stagingRoot, hardLink);

    private static BaselineReadCache Open(string fwDataPath, bool coordinateProjectFile,
        CancellationToken cancellationToken, Func<string, string, int>? hardLink = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        using var baselineLease = PanGloss.AssessmentRunLock.AcquireForBaseline(fwDataPath, cancellationToken);
        if (baselineLease is not null && !File.Exists(fwDataPath)) throw new BaselineFolderMissingException(fwDataPath);
        // A live project is never linked: the load would hold FieldWorks' own file.
        if (!coordinateProjectFile && ImmutableSources.IsPublishedBaseline(fwDataPath))
        {
            var store = Path.GetDirectoryName(Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!)!;
            return Linked(fwDataPath, BaselineScratchFactory.StagingRootFor(store), hardLink);
        }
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

    private static BaselineReadCache Linked(string fwDataPath, string stagingRoot, Func<string, string, int>? hardLink)
    {
        var folder = Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!;
        var staging = ScratchCopies.LendWithin(stagingRoot, "baseline-read");
        try
        {
            var loader = new FwDataProjectLoader();
            var factory = hardLink is null
                ? new BaselineScratchFactory(loader)
                : new BaselineScratchFactory(loader, hardLink);
            // Left unmarked: a linked read has nothing to save.
            return new BaselineReadCache(staging,
                loader.LoadScratchCache(factory.Stage(folder, fwDataPath, staging.Path)));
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
