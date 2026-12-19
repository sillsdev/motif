using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>Captured trace nodes and their exact report binding.</summary>
public sealed record RetainedReviewTrace(string TraceId, string ProjectKey, string ReportId, string CaseKey, Side Side,
    string ParserDigest, string GrammarDigest, string ScopeDigest, string Completion, bool CaptureComplete,
    IReadOnlyList<TraceNode> Nodes, ReadingAgreement ReadingAgreement = ReadingAgreement.Unknown);

/// <summary>Stores compressed trace nodes in SQLite payload rows alongside the report's events.</summary>
public static class ReviewTraceArtifacts
{
    private const string TraceKeyPrefix = "\u001ftrace:";

    /// <summary>Writes a trace only while the report still retains its details.</summary>
    public static void Store(MotifDatabase database, RetainedReviewTrace trace)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(trace);
        if (trace.TraceId.Length != 64 || trace.TraceId.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Invalid trace id.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(trace, ReviewJson.Options);
        var (hash, payload, digest) = StoredPayload.CompressWithDigest(bytes);
        var facts = JsonSerializer.Serialize(new
        {
            kind = "trace",
            traceId = trace.TraceId,
            caseKey = trace.CaseKey,
            side = trace.Side,
            digest
        }, ReviewJson.Options);

        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireDetail(connection, transaction, trace.ProjectKey, trace.ReportId);
        ReviewReportRepository.Execute(connection, transaction,
            "INSERT INTO AssessmentWordPayloads (Hash, Payload) VALUES ($hash, $payload) ON CONFLICT(Hash) DO UPDATE SET Payload = CASE WHEN Payload = excluded.Payload THEN Payload ELSE NULL END;",
            ("$hash", hash), ("$payload", payload));
        ReviewReportRepository.Execute(connection, transaction,
            "INSERT OR REPLACE INTO ReviewReportEvents (ReportId, CaseKey, Ordinal, FactsJson, PayloadHash) VALUES ($id, $case, 0, $facts, $hash);",
            ("$id", trace.ReportId), ("$case", TraceKeyPrefix + trace.TraceId), ("$facts", facts), ("$hash", hash));
        transaction.Commit();
    }

    /// <summary>Finds a saved diagnostic for one report case and side without opening its inputs.</summary>
    public static RetainedReviewTrace? Find(MotifDatabase database, string project, string report, string caseKey, Side side)
    {
        ArgumentNullException.ThrowIfNull(database);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireDetail(connection, transaction, project, report);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT e.FactsJson, p.Payload
            FROM ReviewReportEvents e
            LEFT JOIN AssessmentWordPayloads p ON p.Hash = e.PayloadHash
            WHERE e.ReportId = $report
              AND json_extract(e.FactsJson, '$.kind') = 'trace'
              AND json_extract(e.FactsJson, '$.caseKey') = $case
              AND json_extract(e.FactsJson, '$.side') = $side
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$report", report);
        command.Parameters.AddWithValue("$case", caseKey);
        command.Parameters.AddWithValue("$side", side.ToString().ToLowerInvariant());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var trace = ReadRow(reader, project, report, expectedTraceId: null);
        if (trace.CaseKey != caseKey || trace.Side != side)
            throw new InvalidDataException("The retained trace lookup does not match its case.");
        return trace;
    }

    /// <summary>Reads a saved trace without starting a parser.</summary>
    public static RetainedReviewTrace? Read(MotifDatabase database, string project, string report, string traceId)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (traceId.Length != 64 || traceId.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Invalid trace id.");
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireDetail(connection, transaction, project, report);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT e.FactsJson, p.Payload
            FROM ReviewReportEvents e
            LEFT JOIN AssessmentWordPayloads p ON p.Hash = e.PayloadHash
            WHERE e.ReportId = $report AND e.CaseKey = $case AND e.Ordinal = 0
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$report", report);
        command.Parameters.AddWithValue("$case", TraceKeyPrefix + traceId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRow(reader, project, report, traceId) : null;
    }

    private static RetainedReviewTrace ReadRow(
        Microsoft.Data.Sqlite.SqliteDataReader reader, string project, string report, string? expectedTraceId)
    {
        if (reader.IsDBNull(1)) throw new InvalidDataException("The retained trace payload is missing.");
        using var facts = JsonDocument.Parse(reader.GetString(0));
        var expectedDigest = facts.RootElement.TryGetProperty("digest", out var digestProp) ? digestProp.GetString() : null;
        var jsonBytes = StoredPayload.DecompressBytes((byte[])reader.GetValue(1));
        if (expectedDigest is not null && !string.Equals(Convert.ToHexStringLower(SHA256.HashData(jsonBytes)), expectedDigest, StringComparison.Ordinal))
            throw new InvalidDataException("The retained trace payload digest does not match.");
        var trace = JsonSerializer.Deserialize<RetainedReviewTrace>(jsonBytes, ReviewJson.Options)
            ?? throw new InvalidDataException("Invalid retained trace.");
        if ((expectedTraceId is not null && trace.TraceId != expectedTraceId) || trace.ProjectKey != project ||
            trace.ReportId != report || trace.Nodes.Count > 10_000)
            throw new InvalidDataException("The retained trace does not match its report.");
        return trace;
    }

    private static void RequireDetail(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string project, string report)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT DetailAvailable FROM ReviewReports WHERE ProjectKey=$project AND ReportId=$report;";
        command.Parameters.AddWithValue("$project", project);
        command.Parameters.AddWithValue("$report", report);
        if (command.ExecuteScalar() is not long available || available == 0) throw new ReviewDetailUnavailableException();
    }
}
