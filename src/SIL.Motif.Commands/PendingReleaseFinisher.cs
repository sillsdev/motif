using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Finishes the release that an Apply or a Baseline capture skipped because the project's parse lease was busy.
/// An Assess (and so a Trial, which runs one) calls it as soon as it holds the lease.
/// </summary>
internal static class PendingReleaseFinisher
{
    /// <summary>Does what the project's marker lists, then clears the marker unless more work was marked meanwhile.</summary>
    internal static void Finish(MotifDatabase database, ProjectLocator project, ProjectParseLease lease,
        string? managedRoot, CancellationToken cancellationToken)
    {
        var root = managedRoot ?? RunnerOptions.ResolveRoot();
        var key = ProjectWorkspaceKey.Compute(project);
        var work = PendingRelease.Read(root, key, out var stamp);
        if (work is null) return;
        try
        {
            if (work.Rows) StorePruneCommand.ReleaseSuperseded(database, project, lease, [], root, cancellationToken);
            if (work.BaselineDigests.Count > 0 &&
                BaselineSupersede.Release(database, root, key, work.BaselineDigests, lease, cancellationToken).Pending.Count > 0)
                return;
            PendingRelease.ClearIfUnchanged(root, key, stamp);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ProjectDiagnosticLog.Append(project.FullFwDataPath, "A pending release could not finish; the next start retries it.", exception);
        }
    }
}
