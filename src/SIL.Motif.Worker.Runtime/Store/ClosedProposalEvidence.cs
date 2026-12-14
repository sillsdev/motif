using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Store;

/// <summary>What one eviction of closed-Proposal Trial evidence removed.</summary>
/// <param name="Proposals">The closed Proposals that held Trial evidence this eviction removed.</param>
/// <param name="Jobs">The Trial Jobs removed.</param>
/// <param name="Assessments">The Assessments removed.</param>
/// <param name="RemovedInvocations">The run directories nothing else needs, for the caller to delete after commit.</param>
/// <param name="ExportKeys">The keys of the removed Trial Jobs, which name their export and ledger files.</param>
internal sealed record ClosedEvidenceEviction(int Proposals, int Jobs, int Assessments,
    IReadOnlyList<string> RemovedInvocations, IReadOnlySet<string> ExportKeys)
{
    internal static ClosedEvidenceEviction None { get; } = new(0, 0, 0, [], new HashSet<string>());
}

/// <summary>What the sidecar sweep removed and what the sidecar folders still hold.</summary>
/// <param name="BytesRemoved">The bytes of export, ledger and input files removed.</param>
/// <param name="BytesKept">The bytes the sidecar folders still hold.</param>
internal sealed record SidecarSweep(long BytesRemoved, long BytesKept)
{
    /// <summary>Whether the folders still hold more than <see cref="ClosedProposalEvidence.SidecarBudgetBytes"/>.</summary>
    internal bool OverBudget => BytesKept > ClosedProposalEvidence.SidecarBudgetBytes;
}

/// <summary>
/// Evicts the Trial evidence of closed Proposals (ADR 0023): their Trial Jobs, review reports, export bindings,
/// Assessments, and the export, ledger and input files beside the store. A live Proposal (proposed, deferred or a
/// Draft), the last <see cref="AppliedKept"/> applied, and anything a Receipt, Report, pin or active job still needs
/// are never touched. Evicted evidence is derived; a Trial can be rerun.
/// </summary>
internal static class ClosedProposalEvidence
{
    /// <summary>The applied Proposals whose Trial evidence is kept, newest first; it matches the three pre-upgrade backups kept.</summary>
    internal const int AppliedKept = 3;

    /// <summary>The bytes the sidecar folders (trial exports, review evidence and inputs) should hold: 1 GiB.</summary>
    internal const long SidecarBudgetBytes = 1024L * 1024 * 1024;

    private const string ExportBindingPrefix = "trial-export/";
    private static readonly TimeSpan UnboundAge = TimeSpan.FromHours(1);

    private const string ActiveJobs = "('queued', 'running', 'waiting-for-baseline', 'waiting-for-project-host')";

    /// <summary>
    /// The select that finds each Trial Job's Proposal and each active job. It reads job rows only: the Proposal is the
    /// stored <c>TrialProposalId</c>, so no Job input, which for a large Proposal is hundreds of megabytes, is parsed.
    /// </summary>
    internal const string OwnersSql = $"""
        SELECT JobId, Status IN {ActiveJobs}, TrialProposalId FROM Jobs WHERE Kind = 'trial' OR Status IN {ActiveJobs};
        """;

    /// <summary>The key a Trial Job's export and ledger files carry: the hex SHA-256 of its id.</summary>
    internal static string KeyOf(string jobId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(jobId)));

    /// <summary>The closed Proposals whose Trial evidence may go: not live, and not among the last applied.</summary>
    internal static IReadOnlyList<string> EvictableProposals(SqliteConnection connection, SqliteTransaction transaction)
    {
        var ids = new List<string>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ProposalId FROM (
                SELECT p.ProposalId, p.Status, p.DraftName,
                       ROW_NUMBER() OVER (PARTITION BY p.Status = 'applied' ORDER BY
                           COALESCE((SELECT MAX(r.RecordedUtc) FROM Receipts r WHERE r.ProposalId = p.ProposalId), '') DESC,
                           p.ProposalId DESC) AS rank
                FROM Proposals p
            )
            WHERE DraftName IS NULL
              AND (Status IN ('rejected', 'withdrawn', 'superseded') OR (Status = 'applied' AND rank > $kept))
            ORDER BY ProposalId;
            """;
        command.Parameters.AddWithValue("$kept", AppliedKept);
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
        ProjectParseLease? lease, IReadOnlyCollection<string> currentEvidence, bool fullPass = false)
    {
        lease?.EnsureHeld(connection);
        var proposals = EvictableProposals(connection, transaction)
            .Where(id => AssessmentRetention.CountPhonologyExampleSetReferences(connection, transaction, id) == 0)
            .ToHashSet(StringComparer.Ordinal);
        if (proposals.Count == 0) return ClosedEvidenceEviction.None;

        var active = new HashSet<string>(StringComparer.Ordinal);
        var jobIds = new HashSet<string>(StringComparer.Ordinal);
        var owners = new HashSet<string>(StringComparer.Ordinal);
        using (var jobs = connection.CreateCommand())
        {
            jobs.Transaction = transaction;
            jobs.CommandText = OwnersSql;
            using var reader = jobs.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt64(1) != 0) { active.Add(reader.GetString(0)); continue; }
                if (!reader.IsDBNull(2) && proposals.Contains(reader.GetString(2)))
                {
                    jobIds.Add(reader.GetString(0));
                    owners.Add(reader.GetString(2));
                }
            }
        }
        var keys = jobIds.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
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
                keys.Add(KeyOf(reader.GetString(1)));
                owners.Add(reader.GetString(2));
            }
        }
        using (var bindings = connection.CreateCommand())
        {
            bindings.Transaction = transaction;
            bindings.CommandText = """
                SELECT ReportId, json_extract(ReportJson, '$.proposalId') FROM Reports
                WHERE Kind = 'trial-export-binding' AND json_valid(ReportJson);
                """;
            using var reader = bindings.ExecuteReader();
            while (reader.Read())
                if (!reader.IsDBNull(1) && proposals.Contains(reader.GetString(1)) &&
                    reader.GetString(0).StartsWith(ExportBindingPrefix, StringComparison.Ordinal) &&
                    !active.Any(job => KeyOf(job) == reader.GetString(0)[ExportBindingPrefix.Length..]))
                {
                    keys.Add(reader.GetString(0)[ExportBindingPrefix.Length..]);
                    owners.Add(reader.GetString(1));
                }
        }

        foreach (var key in keys) Execute(connection, transaction, "DELETE FROM Reports WHERE ReportId = $id;", ExportBindingPrefix + key);
        foreach (var report in reviewReports)
            Execute(connection, transaction, "DELETE FROM ReviewReports WHERE ReportId = $id;", report);
        foreach (var job in jobIds)
            Execute(connection, transaction, "DELETE FROM Jobs WHERE JobId = $id;", job);
        if (owners.Count == 0 && !fullPass) return ClosedEvidenceEviction.None;

        var sweep = fullPass ? proposals : owners;
        var before = AssessmentCounts(connection, transaction, sweep);
        var assessments = AssessmentRetention.SweepClosedProposals(connection, transaction, lease, sweep, currentEvidence,
            out var invocations);
        var after = AssessmentCounts(connection, transaction, sweep);
        var released = owners.Concat(before.Where(pair => after.GetValueOrDefault(pair.Key) < pair.Value).Select(pair => pair.Key))
            .ToHashSet(StringComparer.Ordinal);
        return new ClosedEvidenceEviction(released.Count, jobIds.Count, assessments, invocations, keys);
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
    /// After the eviction committed, deletes the export files no binding names (a stored binding names its file by key),
    /// then the ledger, input and Before files no remaining Trial Job needs, and reports what the folders still hold.
    /// An export written less than an hour ago and not yet bound is left, because a publisher moves the file before it
    /// records the binding.
    /// </summary>
    internal static SidecarSweep SweepFiles(MotifDatabase database, CancellationToken cancellationToken = default)
    {
        long removed = 0;
        var bound = new HashSet<string>(StringComparer.Ordinal);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ReportId FROM Reports WHERE Kind = 'trial-export-binding';";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (reader.GetString(0).StartsWith(ExportBindingPrefix, StringComparison.Ordinal))
                    bound.Add(reader.GetString(0)[ExportBindingPrefix.Length..]);
        }
        var exports = MotifDatabase.TrialExportDirectory(Path.GetFullPath(database.FullPath));
        try
        {
            if (Directory.Exists(exports) && (File.GetAttributes(exports) & FileAttributes.ReparsePoint) == 0)
                foreach (var path in Directory.EnumerateFiles(exports, "*.json"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = Path.GetFileName(path).Split('.')[0];
                    if (bound.Contains(key) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < UnboundAge) continue;
                    removed += Delete(path);
                }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

        var before = Size(database);
        try { ReviewInputArtifacts.TrySweep(database); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        var kept = Size(database);
        return new SidecarSweep(removed + Math.Max(0, before - kept), kept);
    }

    /// <summary>The bytes the three sidecar folders hold now.</summary>
    internal static long Size(MotifDatabase database)
    {
        var full = Path.GetFullPath(database.FullPath);
        long total = 0;
        foreach (var directory in new[] { MotifDatabase.TrialExportDirectory(full), full + ".review-evidence",
                     full + ".review-inputs", full + ".review-before" })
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

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}
