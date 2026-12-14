using SIL.Motif.Contract.Projects;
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
    /// Called right after a capture or refresh recorded <paramref name="newDigest"/> as the project's Baseline: removes
    /// the Baseline it replaced. A busy parse lease, an unreadable store or an I/O failure never fails the capture; the
    /// work is marked pending for the next Assess, Trial or runner start instead.
    /// </summary>
    public static void ReleaseReplaced(MotifDatabase database, string root, string projectKey, string? previousDigest,
        string newDigest, CancellationToken cancellationToken = default)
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
            var result = Release(database, root, projectKey, [digest], lease, cancellationToken);
            if (result.Pending.Count > 0) PendingRelease.Mark(root, projectKey, rows: false, result.Pending);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            PendingRelease.Mark(root, projectKey, rows: false, [digest]);
        }
    }

    private static string Normalize(string digest) =>
        digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest;
}
