using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Store;

/// <summary>What one eviction of closed-Proposal Trial evidence removed.</summary>
/// <param name="Proposals">The closed Proposals that held Trial evidence this eviction removed.</param>
/// <param name="Jobs">The Trial Jobs removed.</param>
/// <param name="Assessments">The Assessments removed.</param>
/// <param name="RemovedInvocations">The run directories nothing else needs, for the caller to delete after commit.</param>
/// <param name="EvictedReviewReportIds">The review report ids removed.</param>
internal sealed record ClosedEvidenceEviction(int Proposals, int Jobs, int Assessments,
    IReadOnlyList<string> RemovedInvocations,
    IReadOnlyList<string>? EvictedReviewReportIds = null)
{
    internal static ClosedEvidenceEviction None { get; } = new(0, 0, 0, [], []);
}

/// <summary>What the sidecar sweep removed and what the sidecar folders still hold.</summary>
/// <param name="BytesRemoved">The bytes of sidecar and input files removed.</param>
/// <param name="BytesKept">The bytes the sidecar folders still hold.</param>
internal sealed record SidecarSweep(long BytesRemoved, long BytesKept)
{
    /// <summary>Whether the folders still hold more than <see cref="ClosedProposalEvidence.SidecarBudgetBytes"/>.</summary>
    internal bool OverBudget => BytesKept > ClosedProposalEvidence.SidecarBudgetBytes;
}

/// <summary>
/// Evicts the Trial evidence of closed Proposals (ADR 0023): their Trial Jobs, review reports,
/// Assessments, and the input files beside the store. A live Proposal (proposed, deferred or a
/// Draft), and anything a Receipt, Report, pin or active job still needs
/// are never touched. Nor is the newest Trial Job whose screen says what one costs, which the next Trial's screen rule reads. Evicted evidence is derived; a Trial can be rerun.
/// </summary>
internal static class ClosedProposalEvidence
{
    /// <summary>The bytes the sidecar folders should hold: 1 GiB.</summary>
    internal const long SidecarBudgetBytes = 1024L * 1024 * 1024;

    private const string ActiveJobs = "('queued', 'running', 'waiting-for-baseline', 'waiting-for-project-host')";

    /// <summary>
    /// The select that finds each Trial Job's Proposal and each active job. It reads job rows only: the Proposal is the
    /// stored <c>TrialProposalId</c>, so this select reads no Job input, which for a large Proposal is hundreds of megabytes. Finding
    /// the Trial Job to keep for its screen record does read inputs, one at a time from the newest Trial, until one answers or
    /// <see cref="JobRepository.ScreenRecordJobs"/> have been read.
    /// </summary>
    internal const string OwnersSql = $"""
        SELECT JobId, Status IN {ActiveJobs}, TrialProposalId FROM Jobs WHERE Kind = 'trial' OR Status IN {ActiveJobs};
        """;

    /// <summary>The closed Proposals whose Trial evidence may go: every one that is not live, applied ones included.</summary>
    internal static IReadOnlyList<string> EvictableProposals(SqliteConnection connection, SqliteTransaction transaction)
    {
        var ids = new List<string>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ProposalId FROM Proposals
            WHERE DraftName IS NULL AND Status IN ('rejected', 'withdrawn', 'superseded', 'applied')
            ORDER BY ProposalId;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    /// Removes the Trial evidence rows of every evictable closed Proposal inside the caller's transaction, which holds
    /// the project parse lease, and then the Assessments of the Proposals that lost rows. Files go afterwards, through
    /// <see cref="SweepFiles"/>. When nothing lost a row the Assessment scan is skipped, so a pass with nothing to
    /// release reads only Job inputs; <paramref name="fullPass"/> (explicit store prune) scans every closed Proposal's
    /// Assessments regardless, to release what a Receipt or Report stopped holding.
    /// </summary>
    /// <param name="currentEvidence">The Assessments the project's current Evidence Set needs; they stay.</param>
    internal static ClosedEvidenceEviction Evict(SqliteConnection connection, SqliteTransaction transaction,
        ProjectParseLease lease, IReadOnlyCollection<string> currentEvidence, bool fullPass = false)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.EnsureHeld(connection);
        using var plan = new RetentionPlan(connection, transaction);
        var eviction = PlanEviction(connection, transaction, plan, currentEvidence, fullPass);
        plan.Replay(lease, default, null);
        return eviction;
    }

    /// <summary>Records what <see cref="Evict"/> would remove, deleting nothing.</summary>
    internal static ClosedEvidenceEviction PlanEviction(SqliteConnection connection, SqliteTransaction transaction,
        RetentionPlan plan, IReadOnlyCollection<string> currentEvidence, bool fullPass = false,
        AssessmentRetention.RetentionCache? cache = null)
    {
        var proposals = EvictableProposals(connection, transaction)
            .Where(id => AssessmentRetention.CountPhonologyExampleSetReferences(connection, transaction, id) == 0)
            .ToHashSet(StringComparer.Ordinal);
        if (proposals.Count == 0) return ClosedEvidenceEviction.None;

        var active = new HashSet<string>(StringComparer.Ordinal);
        var jobIds = new HashSet<string>(StringComparer.Ordinal);
        var owners = new HashSet<string>(StringComparer.Ordinal);
        // The project's screen rule has no memory but these jobs' rows, so the newest of each class stays.
        foreach (var screened in JobRepository.ScreenRecordsNewestFirst(connection, transaction)
                     .DistinctBy(record => record.Affected.ScreenCost?.Class))
            active.Add(screened.JobId);
        using (var jobs = connection.CreateCommand())
        {
            jobs.Transaction = transaction;
            jobs.CommandText = OwnersSql;
            using var reader = jobs.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt64(1) != 0 || active.Contains(reader.GetString(0))) { active.Add(reader.GetString(0)); continue; }
                if (!reader.IsDBNull(2) && proposals.Contains(reader.GetString(2)))
                {
                    jobIds.Add(reader.GetString(0));
                    owners.Add(reader.GetString(2));
                }
            }
        }
        var reviewReports = new List<string>();
        using (var reports = connection.CreateCommand())
        {
            reports.Transaction = transaction;
            reports.CommandText = "SELECT ReportId, TrialJobId, ProposalId FROM ReviewReports;";
            using var reader = reports.ExecuteReader();
            while (reader.Read())
            {
                if (!proposals.Contains(reader.GetString(2)) || active.Contains(reader.GetString(1))) continue;
                reviewReports.Add(reader.GetString(0));
                owners.Add(reader.GetString(2));
            }
        }

        plan.RecordJobs(jobIds, reviewReports);
        cache?.MarkJobsRemoved(jobIds, reviewReports);
        if (owners.Count == 0 && !fullPass) return ClosedEvidenceEviction.None;

        var sweep = fullPass ? proposals : owners;
        var before = AssessmentCounts(connection, transaction, sweep);
        var assessments = AssessmentRetention.PlanClosedProposals(connection, transaction, plan, sweep, currentEvidence,
            out var invocations, cache);
        var after = AssessmentCounts(connection, transaction, sweep);
        var released = owners.Concat(before.Where(pair => after.GetValueOrDefault(pair.Key) < pair.Value).Select(pair => pair.Key))
            .ToHashSet(StringComparer.Ordinal);
        return new ClosedEvidenceEviction(released.Count, jobIds.Count, assessments, invocations, reviewReports);
    }

    /// <summary>Deletes the review reports and Trial Jobs of an eviction.</summary>
    internal static void DeleteJobRows(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<string> reviewReportIds, IEnumerable<string> jobIds)
    {
        foreach (var report in reviewReportIds)
            Execute(connection, transaction, "DELETE FROM ReviewReports WHERE ReportId = $id;", report);
        foreach (var job in jobIds)
            Execute(connection, transaction, "DELETE FROM Jobs WHERE JobId = $id;", job);
        if (reviewReportIds.Any()) AssessmentRetention.RemoveUnusedPayloads(connection, transaction);
    }

    private static Dictionary<string, int> AssessmentCounts(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlySet<string> proposals)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT ProposalId, COUNT(*) FROM Assessments WHERE ProposalId IS NOT NULL GROUP BY ProposalId;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (proposals.Contains(reader.GetString(0))) counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    /// <summary>
    /// After the eviction committed, deletes input, Before, legacy export/reading/evidence and job input files
    /// no remaining Trial Job or report needs, and reports what the folders still hold.
    /// </summary>
    internal static SidecarSweep SweepFiles(MotifDatabase database, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? allowed = null, IReadOnlyCollection<string>? evictedReviewReportIds = null)
    {
        var before = Size(database);
        try { ReviewInputArtifacts.TrySweep(database, allowed); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        foreach (var directory in LegacyDirectories(database.FullPath).Where(path => allowed is null || allowed.Contains(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteDirectory(directory);
        }
        // Under the write lock, so no job can be stored between reading which files are named and deleting the rest.
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var file in JobWordLists.Unretained(connection, transaction, database.FullPath, DateTime.UtcNow)
                .Where(path => allowed is null || allowed.Contains(path)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Delete(file);
            }
            transaction.Commit();
        }
        foreach (var file in ParseResumeStore.Expired(MotifDataPaths.ParseResume(database.FullPath), DateTime.UtcNow)
            .Where(path => allowed is null || allowed.Contains(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Delete(file);
        }
        var kept = Size(database);
        return new SidecarSweep(Math.Max(0, before - kept), kept);
    }

    /// <summary>Returns leftover legacy Trial sidecar folders from older versions for cleanup.</summary>
    internal static IReadOnlyList<string> LegacyDirectories(string databasePath)
    {
        var full = MachineScope.FullPath(databasePath);
        return new[] { MotifDataPaths.TrialExports(full), MotifDataPaths.ReviewReadings(full), MotifDataPaths.ReviewEvidence(full) }
            .Where(IsRegularDirectory).ToArray();
    }

    private static bool IsRegularDirectory(string path)
    {
        try { return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The bytes the sidecar folders hold now.</summary>
    internal static long Size(MotifDatabase database)
    {
        var full = MachineScope.FullPath(database.FullPath);
        long total = 0;
        foreach (var directory in new[] { MotifDataPaths.TrialExports(full),
                     MotifDataPaths.ReviewEvidence(full),
                     MotifDataPaths.ReviewInputs(full),
                     MotifDataPaths.ReviewBefore(full),
                     MotifDataPaths.ReviewReadings(full),
                     MotifDataPaths.JobInputs(full),
                     MotifDataPaths.ParseResume(full) })
        {
            try
            {
                if (Directory.Exists(directory))
                    total += new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories)
                        .Sum(file => file.Length);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return total;
    }

    private static long Delete(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            File.Delete(path);
            return length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    internal static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}
