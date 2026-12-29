using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>One Answer about a word the FieldWorks project does not hold.</summary>
/// <param name="FormKey">The word in NFD.</param>
/// <param name="Form">The word as the Answer wrote it.</param>
/// <param name="Signature">The Reading signature's canonical JSON.</param>
/// <param name="Agent">Who answered: <see cref="CorpusWordOpinionAgents"/>.</param>
/// <param name="Decision"><c>approve</c> or <c>disapprove</c>.</param>
/// <param name="Rationale">Why, or null.</param>
/// <param name="ProposalId">The Proposal that recorded the Answer.</param>
/// <param name="ReceiptId">The Receipt of the Apply that carried it, or null when recovered without one.</param>
public sealed record CorpusWordOpinion(string FormKey, string Form, string Signature, string Agent, string Decision,
    string? Rationale, string ProposalId, string? ReceiptId);

/// <summary>The agents a store opinion can name.</summary>
public static class CorpusWordOpinionAgents
{
    public const string Person = "person";
    public const string Assistant = "Motif assistant";
}

/// <summary>
/// The Answers about words the FieldWorks project does not hold. A newer Answer on the same word and Reading ends the
/// older one; an ended row stays as history. Writing the same Proposal's Answer again changes nothing, so a recovery can repeat it.
/// </summary>
public sealed class CorpusWordOpinionRepository(MotifDatabase database)
{
    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Records the Answers in one transaction, ending any standing Answer of another Proposal on the same word and Reading.</summary>
    public void Record(IReadOnlyList<CorpusWordOpinion> opinions, DateTime utc)
    {
        ArgumentNullException.ThrowIfNull(opinions);
        if (opinions.Count == 0) return;
        var now = utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var opinion in opinions)
        {
            // A Proposal's own row stays as it was, so an older Proposal applied again never revives its ended Answer.
            if (Exists(connection, transaction, opinion)) continue;
            Run(connection, transaction,
                "UPDATE CorpusWordOpinions SET EndedUtc = $now, EndedKind = CASE WHEN Decision = $decision THEN 'superseded' ELSE 'overturned' END " +
                "WHERE FormKey = $key AND Signature = $signature AND Agent = $agent AND ProposalId <> $proposal AND EndedUtc IS NULL;",
                ("$now", now), ("$decision", opinion.Decision), ("$key", opinion.FormKey), ("$signature", opinion.Signature),
                ("$agent", opinion.Agent), ("$proposal", opinion.ProposalId));
            Run(connection, transaction,
                "INSERT INTO CorpusWordOpinions (FormKey, Signature, Agent, ProposalId, Form, Source, Decision, Rationale, ReceiptId, RecordedUtc) " +
                "VALUES ($key, $signature, $agent, $proposal, $form, 'answer', $decision, $rationale, $receipt, $now);",
                ("$key", opinion.FormKey), ("$signature", opinion.Signature), ("$agent", opinion.Agent), ("$proposal", opinion.ProposalId),
                ("$form", opinion.Form), ("$decision", opinion.Decision), ("$rationale", opinion.Rationale),
                ("$receipt", opinion.ReceiptId), ("$now", now));
        }
        transaction.Commit();
    }

    private static bool Exists(SqliteConnection connection, SqliteTransaction transaction, CorpusWordOpinion opinion)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM CorpusWordOpinions WHERE FormKey = $key AND Signature = $signature AND Agent = $agent AND ProposalId = $proposal;";
        command.Parameters.AddWithValue("$key", opinion.FormKey);
        command.Parameters.AddWithValue("$signature", opinion.Signature);
        command.Parameters.AddWithValue("$agent", opinion.Agent);
        command.Parameters.AddWithValue("$proposal", opinion.ProposalId);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>The standing Answers about the words (each in NFD), keyed by word.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<CorpusWordOpinion>> Standing(IEnumerable<string> formKeys)
    {
        ArgumentNullException.ThrowIfNull(formKeys);
        var result = new Dictionary<string, IReadOnlyList<CorpusWordOpinion>>(StringComparer.Ordinal);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FormKey, Form, Signature, Agent, Decision, Rationale, ProposalId, ReceiptId FROM CorpusWordOpinions " +
            "WHERE FormKey = $key AND EndedUtc IS NULL ORDER BY Signature, Agent;";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        foreach (var form in formKeys.Distinct(StringComparer.Ordinal))
        {
            key.Value = form;
            var rows = new List<CorpusWordOpinion>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
            if (rows.Count > 0) result[form] = rows;
        }
        return result;
    }

    /// <summary>Every standing Answer with when it was recorded, by word.</summary>
    public IReadOnlyList<(CorpusWordOpinion Opinion, string RecordedUtc)> AllStanding()
    {
        var rows = new List<(CorpusWordOpinion, string)>();
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FormKey, Form, Signature, Agent, Decision, Rationale, ProposalId, ReceiptId, RecordedUtc " +
            "FROM CorpusWordOpinions WHERE EndedUtc IS NULL ORDER BY FormKey, Signature, Agent, ProposalId;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add((new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)), reader.GetString(8)));
        return rows;
    }

    /// <summary>How many Answers no longer stand.</summary>
    public int EndedCount()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM CorpusWordOpinions WHERE EndedUtc IS NOT NULL;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Every Answer a Proposal recorded, ended or not.</summary>
    public IReadOnlyList<CorpusWordOpinion> ForProposal(string proposalId)
    {
        var rows = new List<CorpusWordOpinion>();
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FormKey, Form, Signature, Agent, Decision, Rationale, ProposalId, ReceiptId FROM CorpusWordOpinions " +
            "WHERE ProposalId = $proposal ORDER BY FormKey, Signature, Agent;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        return rows;
    }

    private static void Run(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
