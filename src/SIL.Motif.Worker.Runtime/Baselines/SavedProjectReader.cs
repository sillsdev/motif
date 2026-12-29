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

    /// <summary>Whether the saved project has the bytes of <paramref name="baseline"/>, whose copy is still whole.</summary>
    internal static bool IsBaseline(ProjectLocator project, BaselineRecord baseline, CancellationToken cancellationToken) =>
        Readable(() => BaselineCapturePublisher.IsIntact(baseline.FwDataPath, baseline.Token.BundleDigest, cancellationToken)) &&
        SavedHas(project, baseline.Token.BundleDigest, cancellationToken);

    private static bool SavedHas(ProjectLocator project, string digest, CancellationToken cancellationToken) => Readable(() =>
    {
        using var startup = ProjectStartupGate.Enter(project.FullFwDataPath, cancellationToken, sourceIndex: true);
        return BaselineCapturePublisher.SavedProjectHas(project.FullFwDataPath, digest, cancellationToken);
    });

    /// <exception cref="BaselineStagingException">The Baseline could not be hard-linked.</exception>
    internal static BaselineReadCache Open(MotifDatabase database, ProjectLocator project,
        CancellationToken cancellationToken) =>
        OpenBaselineAsSaved(database, project, cancellationToken) ??
        BaselineReadCache.OpenWithCoordinatedCopy(project.FullFwDataPath, cancellationToken);

    private static BaselineReadCache? OpenBaselineAsSaved(MotifDatabase database, ProjectLocator project,
        CancellationToken cancellationToken)
    {
        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        if (baseline is null) return null;
        var digest = baseline.Token.BundleDigest;
        if (!Saved() || !Readable(() => BaselineCapturePublisher.IsIntact(baseline.FwDataPath, digest, cancellationToken)))
            return null;
        BetweenCheckAndRead.Value?.Invoke();
        BaselineReadCache reader;
        try { reader = BaselineReadCache.Open(baseline.FwDataPath); }
        // Released since it was recorded as current.
        catch (BaselineFolderMissingException) { return null; }
        var keep = false;
        try
        {
            // Hashed again once loaded: a save made meanwhile must not be answered with the Baseline.
            keep = Saved();
            return keep ? reader : null;
        }
        finally
        {
            if (!keep) reader.Dispose();
        }

        bool Saved() => SavedHas(project, digest, cancellationToken);
    }

    // What cannot be read is not "the same": the copy reads the project and names the fault.
    private static bool Readable(Func<bool> check)
    {
        try { return check(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
