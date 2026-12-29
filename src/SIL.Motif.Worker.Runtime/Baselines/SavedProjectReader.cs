using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Baselines;

/// <summary>
/// Reads the saved project as it stands. When its captured files have the current Baseline's digest, the Baseline is
/// read through a link; otherwise the project is copied. The live project is never linked.
/// </summary>
internal static class SavedProjectReader
{
    /// <summary>Runs between finding the saved project equal to the Baseline and reading the Baseline, in tests.</summary>
    internal static readonly AsyncLocal<Action?> BetweenCheckAndRead = new();

    /// <exception cref="BaselineStagingException">The Baseline could not be hard-linked.</exception>
    internal static BaselineReadCache Open(MotifDatabase database, ProjectLocator project,
        CancellationToken cancellationToken) =>
        OpenBaselineAsSaved(database, project, path => Own(BaselineReadCache.Open(path)), cancellationToken)?.Reader ??
        BaselineReadCache.OpenWithCoordinatedCopy(project.FullFwDataPath, cancellationToken);

    /// <summary><see cref="Open"/> as a lease of its own.</summary>
    internal static BaselineReadLease OpenOwn(MotifDatabase database, ProjectLocator project,
        CancellationToken cancellationToken) =>
        new(Open(database, project, cancellationToken), owned: true);

    /// <summary>
    /// <see cref="Open"/> through the open <see cref="BaselineReadScope"/> when the saved project is the Baseline. A
    /// saved project that differs is copied after the scope's load is released, so one load is held at a time; no
    /// other lease of the scope may be in use.
    /// </summary>
    internal static BaselineReadLease OpenShared(MotifDatabase database, ProjectLocator project,
        CancellationToken cancellationToken)
    {
        if (OpenBaselineAsSaved(database, project, path => Leased(BaselineReadScope.Open(path)), cancellationToken)
                is { } asSaved)
            return asSaved.Lease;
        BaselineReadScope.ReleaseActiveCache();
        return new BaselineReadLease(
            BaselineReadCache.OpenWithCoordinatedCopy(project.FullFwDataPath, cancellationToken), owned: true);
    }

    private sealed record Loaded(BaselineReadCache? Reader, BaselineReadLease Lease, IDisposable Release);

    private static Loaded Own(BaselineReadCache reader) =>
        new(reader, new BaselineReadLease(reader, owned: true), reader);

    private static Loaded Leased(BaselineReadLease lease) => new(null, lease, lease);

    private static Loaded? OpenBaselineAsSaved(MotifDatabase database, ProjectLocator project,
        Func<string, Loaded> load, CancellationToken cancellationToken)
    {
        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        if (baseline is null) return null;
        var digest = baseline.Token.BundleDigest;
        if (!Saved() || !Readable(() => BaselineCapturePublisher.IsIntact(baseline.FwDataPath, digest, cancellationToken)))
            return null;
        BetweenCheckAndRead.Value?.Invoke();
        Loaded loaded;
        try { loaded = load(baseline.FwDataPath); }
        // Released since it was recorded as current.
        catch (BaselineFolderMissingException) { return null; }
        var keep = false;
        try
        {
            // Hashed again once loaded: a save made meanwhile must not be answered with the Baseline.
            keep = Saved();
            return keep ? loaded : null;
        }
        finally
        {
            if (!keep) loaded.Release.Dispose();
        }

        bool Saved() => Readable(() =>
        {
            using var startup = ProjectStartupGate.Enter(project.FullFwDataPath, cancellationToken, sourceIndex: true);
            return BaselineCapturePublisher.SavedProjectHas(project.FullFwDataPath, digest, cancellationToken);
        });
    }

    // What cannot be read is not "the same": the copy reads the project and names the fault.
    private static bool Readable(Func<bool> check)
    {
        try { return check(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
