using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

internal static class ReviewReportRetention
{
    internal const string ReleasedCode = "detail-released";
    internal const string SupersededCode = "detail-superseded";
    internal const string StoreBudgetCode = "store-budget";
    internal const string OverBudgetCode = "store-over-budget";

    internal const int ProtectedRecentProposals = 3;

    // Frees the oldest detail of other Proposals until the new report fits; returns the Proposals it touched.
    internal static IReadOnlyCollection<string> EvictOthers(SqliteConnection connection, SqliteTransaction transaction,
        string proposalId, long needed, long budget, long held, string droppedUtc)
    {
        var victims = new List<(string Id, string Proposal, long Bytes)>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                WITH latest AS (
                  SELECT ProposalId, MAX({ReviewReportRepository.JudgedAtSql()}) AS Newest FROM ReviewReports WHERE ProposalId != $proposal GROUP BY ProposalId
                  ORDER BY Newest DESC LIMIT $keep)
                SELECT r.ReportId,r.ProposalId,r.DetailBytes FROM ReviewReports r
                WHERE r.ProposalId != $proposal AND r.DetailAvailable=1
                  AND NOT EXISTS (SELECT 1 FROM latest l WHERE l.ProposalId=r.ProposalId AND l.Newest={ReviewReportRepository.JudgedAtSql("r")})
                ORDER BY r.CreatedUtc,r.ReportId;
                """;
            command.Parameters.AddWithValue("$keep", ProtectedRecentProposals - 1);
            command.Parameters.AddWithValue("$proposal", proposalId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) victims.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, proposal, bytes) in victims)
        {
            if (held + needed <= budget) break;
            ReleaseReport(connection, transaction, id, StoreBudgetCode,
                $"Report detail was released at {droppedUtc} because the review store needed the space for a newer Trial. Re-run the Trial to regenerate it.",
                clearInputs: true);
            held -= bytes;
            touched.Add(proposal);
        }
        if (touched.Count > 0) AssessmentRetention.RemoveUnusedPayloads(connection, transaction);
        return touched;
    }

    internal static void DropDetail(SqliteConnection connection, SqliteTransaction transaction, string proposalId, string droppedUtc) =>
        Release(connection, transaction, proposalId, ReleasedCode,
            $"Report detail was released at {droppedUtc} after the Proposal decision.");

    // Frees the detail of the Proposal's earlier Trials so the newest keeps its own.
    internal static bool Supersede(SqliteConnection connection, SqliteTransaction transaction, string proposalId, string droppedUtc,
        string? exceptReportId = null) =>
        Release(connection, transaction, proposalId, SupersededCode,
            $"Report detail was released at {droppedUtc} because a newer Trial superseded this one and the review store needed the space.",
            exceptReportId);

    internal static void ReleaseSingle(SqliteConnection connection, SqliteTransaction transaction, string reportId, string droppedUtc)
    {
        ReleaseReport(connection, transaction, reportId, SupersededCode,
            $"Report detail was released at {droppedUtc} because a newer Trial superseded this one and the review store needed the space.",
            clearInputs: true);
        AssessmentRetention.RemoveUnusedPayloads(connection, transaction);
    }

    private static bool Release(SqliteConnection connection, SqliteTransaction transaction, string proposalId, string code, string message,
        string? exceptReportId = null)
    {
        var reports = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = exceptReportId is null
                ? "SELECT ReportId FROM ReviewReports WHERE ProposalId=$proposal AND (DetailAvailable=1 OR InputReferencesJson != '[]');"
                : "SELECT ReportId FROM ReviewReports WHERE ProposalId=$proposal AND ReportId != $except AND (DetailAvailable=1 OR InputReferencesJson != '[]');";
            command.Parameters.AddWithValue("$proposal", proposalId);
            if (exceptReportId is not null) command.Parameters.AddWithValue("$except", exceptReportId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) reports.Add(reader.GetString(0));
        }
        foreach (var id in reports) ReleaseReport(connection, transaction, id, code, message, clearInputs: true);
        if (reports.Count > 0) AssessmentRetention.RemoveUnusedPayloads(connection, transaction);
        return reports.Count > 0;
    }

    private static void ReleaseReport(SqliteConnection connection, SqliteTransaction transaction, string id, string code, string message, bool clearInputs)
    {
        string json, digest;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT SummaryJson,SummaryDigest FROM ReviewReports WHERE ReportId=$id;";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            reader.Read();
            (json, digest) = (reader.GetString(0), reader.GetString(1));
        }
        if (ReviewReportRepository.Hash(json) != digest) throw new InvalidDataException("Review summary digest does not match.");
        var summary = JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options) ?? throw new InvalidDataException("Invalid review summary.");
        summary = summary with { DetailAvailability = DetailAvailability.Unavailable, Page = null, Word = null, Trace = null,
            Limitations = summary.Limitations.Concat([new Limitation(code, [], message, [])]).ToArray() };
        var updated = JsonSerializer.Serialize(summary, ReviewJson.Options);
        DeleteRows(connection, transaction, id);
        ReviewReportRepository.Execute(connection, transaction,
            $"UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$hash,{(clearInputs ? "InputReferencesJson='[]'," : "")}DetailAvailable=0,DetailBytes=0 WHERE ReportId=$id;",
            ("$json", updated), ("$hash", ReviewReportRepository.Hash(updated)), ("$id", id));
    }

    internal static void DeleteRows(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        foreach (var table in new[] { "ReviewReportCases", "ReviewReportMemberships", "ReviewReportEvents" })
            ReviewReportRepository.Execute(connection, transaction, $"DELETE FROM {table} WHERE ReportId=$id;", ("$id", id));
    }

    internal static HashSet<string> ProtectedTrialJobs(MotifDatabase database)
    {
        var jobs = new HashSet<string>(StringComparer.Ordinal);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT TrialJobId FROM ReviewReports WHERE DetailAvailable=1 OR InputReferencesJson != '[]';";
        using var reader = command.ExecuteReader();
        while (reader.Read()) jobs.Add(reader.GetString(0));
        return jobs;
    }
}
