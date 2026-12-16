using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Baselines;

/// <summary>What releasing a replaced Baseline removed, and whether any of it is still to do.</summary>
/// <param name="Baselines">Baseline folders removed.</param>
/// <param name="Bundles">Parsimony bundles removed.</param>
/// <param name="Pending">The digests still to release because the lease or a store was not available.</param>
public sealed record BaselineSupersedeResult(int Baselines, int Bundles, IReadOnlyList<string> Pending);

/// <summary>
/// Removes the published Baseline a new capture replaced, with the Parsimony bundles built on it, once the new
/// Baseline's row has committed. Anything a Job, Dry Run, Receipt, Report, pin or another project still names stays.
/// </summary>
public static class BaselineSupersede
{
    /// <summary>
    /// Releases each replaced Baseline in <paramref name="digests"/> while the caller holds <paramref name="lease"/>.
    /// A Baseline a pin still names stays; <c>store prune</c> removes it once nothing names it.
    /// </summary>
    public static BaselineSupersedeResult Release(MotifDatabase database, string root, string projectKey,
        IReadOnlyCollection<string> digests, ProjectParseLease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (digests.Count == 0) return new BaselineSupersedeResult(0, 0, []);
        var bundles = 0;
        var cleaner = new EvidenceRetentionCleaner(new EvidenceArtifactRepository(database), WorkspaceOwnership.Bootstrap(root));
        foreach (var digest in digests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bundles += cleaner.CleanReplacedBaseline(projectKey, digest).DeletedBundleIds.Count;
        }
        var removed = UserDataSweep.ReleaseBaselines(root, database.FullPath, digests, cancellationToken, out var deferred);
        return new BaselineSupersedeResult(removed, bundles, deferred ? [.. digests] : []);
    }

    /// <summary>
    /// Holds the shared lease no release can pass and confirms the published <paramref name="fwDataPath"/> is still on
    /// disk; null (nothing held) when a release removed it first, so the caller publishes again.
    /// </summary>
    public static WorkerMutexOwner? HoldIfPresent(string root, string fwDataPath, CancellationToken cancellationToken)
    {
        var lease = AssessmentRunLock.AcquireForBaselineRoot(root, cancellationToken);
        if (File.Exists(fwDataPath)) return lease;
        lease.Dispose();
        return null;
    }

    /// <summary>
    /// Writes the intent to release the Baseline <paramref name="newDigest"/> replaces, before the new row commits, so
    /// a crash after the commit leaves a marker the next Assess, Trial or runner start finishes. A capture that reuses
    /// <paramref name="newDigest"/> also cancels a release still pending for it. Call while holding the lease from
    /// <see cref="HoldIfPresent"/>.
    /// </summary>
    public static void MarkReplacement(string root, string projectKey, string? previousDigest, string newDigest)
    {
        try
        {
            PendingRelease.Unmark(root, projectKey, Normalize(newDigest));
            if (previousDigest is not null && !string.Equals(Normalize(previousDigest), Normalize(newDigest), StringComparison.Ordinal))
                PendingRelease.Mark(root, projectKey, rows: false, [Normalize(previousDigest)]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Called right after a capture or refresh recorded <paramref name="newDigest"/> as the project's Baseline, once it
    /// has released its lease: removes the Baseline it replaced. A busy parse lease, an unreadable store or any other
    /// failure never fails the capture; the pending marker written by <see cref="MarkReplacement"/> stays for the next
    /// Assess, Trial or runner start.
    /// </summary>
    public static void ReleaseReplaced(MotifDatabase database, string root, string projectKey, string? previousDigest,
        string newDigest)
    {
        if (previousDigest is null || string.Equals(Normalize(previousDigest), Normalize(newDigest), StringComparison.Ordinal))
            return;
        var digest = Normalize(previousDigest);
        try
        {
            using var lease = ProjectParseLease.TryAcquire(database);
            if (lease is null)
            {
                PendingRelease.Mark(root, projectKey, rows: false, [digest]);
                return;
            }
            var result = Release(database, root, projectKey, [digest], lease);
            if (result.Pending.Count > 0)
            {
                PendingRelease.Mark(root, projectKey, rows: false, result.Pending);
                LogFailure(database, "a store or a file was not available; the next Assess, Trial or runner start retries it.");
            }
            else
            {
                PendingRelease.Unmark(root, projectKey, digest);
                // Earlier Baselines this project published, held back until now, go too once nothing names them.
                UserDataSweep.ReleaseSupersededBaselines(root, database.FullPath, newDigest, CancellationToken.None, out _);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogFailure(database, exception.GetType().Name + ": " + exception.Message + "; the next Assess, Trial or runner start retries it.");
            try { PendingRelease.Mark(root, projectKey, rows: false, [digest]); }
            catch (Exception marking) when (marking is IOException or UnauthorizedAccessException) { }
        }
    }

    // One line in the project's .motif.log, so a release that kept its marker is not silent.
    private static void LogFailure(MotifDatabase database, string detail)
    {
        try
        {
            File.AppendAllText(Path.ChangeExtension(database.FullPath, ".motif.log"),
                $"{DateTimeOffset.UtcNow:O} Releasing a replaced Baseline failed: {detail}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Normalize(string digest) =>
        digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest;
}
