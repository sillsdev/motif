using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>One word a Proposal lists, with what it asks for.</summary>
/// <param name="Word">The word, in NFD.</param>
/// <param name="Action"><c>add</c>, <c>set-aside</c>, <c>remove</c> or <c>measure</c>.</param>
/// <param name="Reason">Why; null for a word only measured.</param>
/// <param name="ListedBy">Who listed it.</param>
/// <param name="ListedUtc">When it was listed.</param>
/// <param name="AppliedUtc">When Apply carried it out; null until then.</param>
public sealed record ProposalRegressionWord(string Word, string Action, string? Reason, string ListedBy, string ListedUtc, string? AppliedUtc);

/// <summary>The kinds of list a Proposal keeps for the Regression Selection.</summary>
public static class ProposalRegressionActions
{
    /// <summary>The words Apply adds to the Regression Selection.</summary>
    public const string Add = "add";

    /// <summary>The Active words Apply sets aside.</summary>
    public const string SetAside = "set-aside";

    /// <summary>The words Apply deletes from the Regression Selection.</summary>
    public const string Remove = "remove";

    /// <summary>The words the Proposal measures without adding them.</summary>
    public const string Measure = "measure";
}

/// <summary>
/// Stores what a Proposal says about the Regression Selection: the words it adds, sets aside and removes, each with a
/// reason, and the words it only measures. Nothing here touches the Regression Selection itself; Apply does that.
/// </summary>
public sealed class ProposalRegressionWordsRepository(MotifDatabase database)
{
    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Every word the Proposal lists, in ordinal order of the NFD form.</summary>
    public IReadOnlyList<ProposalRegressionWord> Get(string proposalId)
    {
        using var connection = _database.OpenConnection();
        return Read(connection, null, proposalId, openOnly: false);
    }

    /// <summary>The words the Proposal lists that Apply has not yet carried out.</summary>
    public IReadOnlyList<ProposalRegressionWord> Pending(string proposalId)
    {
        using var connection = _database.OpenConnection();
        return Read(connection, null, proposalId, openOnly: true);
    }

    /// <summary>
    /// The Proposal's working set: the words it adds and the words it only measures, until Apply carries the adds out.
    /// Set-aside and remove words are in the Regression Selection already, so a Trial measures them there.
    /// </summary>
    public IReadOnlyList<string> WorkingSet(string proposalId) =>
        Pending(proposalId)
            .Where(word => word.Action is ProposalRegressionActions.Add or ProposalRegressionActions.Measure)
            .Select(word => word.Word).ToArray();

    /// <summary>
    /// Lists words under their actions, replacing any earlier listing of the same word, and removes the words in
    /// <paramref name="drop"/> from the lists. One transaction: when any word cannot be changed, because Apply already carried it
    /// out or a dropped word is not listed, nothing is written.
    /// </summary>
    /// <returns>The words that could not be changed; empty when the edit was written.</returns>
    public IReadOnlyList<string> Edit(string proposalId, IReadOnlyList<(string Action, IReadOnlyList<string> Words)> lists,
        string? reason, string by, string utc, IReadOnlyList<string> drop)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var carried = new List<string>();
        foreach (var (action, words) in lists)
        foreach (var word in words)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO ProposalRegressionWords (ProposalId, Word, Action, Reason, ListedBy, ListedUtc)
                VALUES ($id, $word, $action, $reason, $by, $utc)
                ON CONFLICT (ProposalId, Word) DO UPDATE SET Action = $action, Reason = $reason, ListedBy = $by, ListedUtc = $utc
                WHERE AppliedUtc IS NULL;
                """;
            command.Parameters.AddWithValue("$id", proposalId);
            command.Parameters.AddWithValue("$word", word);
            command.Parameters.AddWithValue("$action", action);
            command.Parameters.AddWithValue("$reason", action == ProposalRegressionActions.Measure ? DBNull.Value : (object?)reason ?? DBNull.Value);
            command.Parameters.AddWithValue("$by", by);
            command.Parameters.AddWithValue("$utc", utc);
            if (command.ExecuteNonQuery() == 0) carried.Add(word);
        }
        foreach (var word in drop)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM ProposalRegressionWords WHERE ProposalId = $id AND Word = $word AND AppliedUtc IS NULL;";
            command.Parameters.AddWithValue("$id", proposalId);
            command.Parameters.AddWithValue("$word", word);
            if (command.ExecuteNonQuery() == 0) carried.Add(word);
        }
        if (carried.Count > 0) transaction.Rollback(); else transaction.Commit();
        return carried;
    }

    /// <summary>Stamps the Proposal's pending words as carried out, in the caller's transaction.</summary>
    public static void MarkApplied(SqliteConnection connection, SqliteTransaction transaction, string proposalId, string utc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE ProposalRegressionWords SET AppliedUtc = $utc WHERE ProposalId = $id AND AppliedUtc IS NULL;";
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$utc", utc);
        command.ExecuteNonQuery();
    }

    /// <summary>Stamps the Proposal's pending words as carried out.</summary>
    public void MarkApplied(string proposalId, string utc)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        MarkApplied(connection, transaction, proposalId, utc);
        transaction.Commit();
    }

    private static List<ProposalRegressionWord> Read(SqliteConnection connection, SqliteTransaction? transaction, string proposalId, bool openOnly)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Word, Action, Reason, ListedBy, ListedUtc, AppliedUtc FROM ProposalRegressionWords " +
            "WHERE ProposalId = $id" + (openOnly ? " AND AppliedUtc IS NULL" : "") + " ORDER BY Word COLLATE BINARY;";
        command.Parameters.AddWithValue("$id", proposalId);
        var words = new List<ProposalRegressionWord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            words.Add(new ProposalRegressionWord(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return words;
    }
}
