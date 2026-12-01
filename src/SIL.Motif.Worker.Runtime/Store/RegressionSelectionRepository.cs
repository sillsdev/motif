using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>One word of the stored Regression Selection.</summary>
public sealed record RegressionWordRecord(
    string Word,
    string State,
    string AddedSource,
    string AddedBy,
    string AddedUtc,
    string AddedReason,
    string? SetAsideUtc,
    string? SetAsideReason,
    IReadOnlyList<string> GrammarObjects,
    string? ResultChangedUtc);

/// <summary>The stored Regression Selection: its limit and every word, in ordinal order of the NFD form.</summary>
public sealed record RegressionSelectionRecord(int Limit, IReadOnlyList<RegressionWordRecord> Words);

/// <summary>
/// Stores the project's one Regression Selection: a Selection row of kind <c>regression</c> that carries the word limit,
/// and one row per word. Nothing here edits it on its own; a caller names each change.
/// </summary>
public sealed class RegressionSelectionRepository(MotifDatabase database)
{
    /// <summary>The name the one Regression Selection is stored under; no other Selection may take it.</summary>
    public const string Name = "regression";

    /// <summary>The word limit a new Regression Selection starts with.</summary>
    public const int DefaultLimit = 5000;

    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Reads the Regression Selection, or returns null when the project has none.</summary>
    public RegressionSelectionRecord? Get()
    {
        using var connection = _database.OpenConnection();
        using var limit = connection.CreateCommand();
        limit.CommandText = "SELECT RegressionWordLimit FROM NamedSelections WHERE Kind = 'regression';";
        var stored = limit.ExecuteScalar();
        if (stored is null) return null;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Word, State, AddedSource, AddedBy, AddedUtc, AddedReason, SetAsideUtc, SetAsideReason,
                GrammarObjectsJson, ResultChangedUtc
            FROM RegressionWords;
            """;
        var words = new List<RegressionWordRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            words.Add(new RegressionWordRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                JsonSerializer.Deserialize<string[]>(reader.GetString(8))!, reader.IsDBNull(9) ? null : reader.GetString(9)));
        words.Sort((left, right) => StringComparer.Ordinal.Compare(left.Word, right.Word));
        return new RegressionSelectionRecord(stored is DBNull ? DefaultLimit : Convert.ToInt32(stored, CultureInfo.InvariantCulture), words);
    }

    /// <summary>Creates the project's Regression Selection with <paramref name="limit"/>; false when it already exists.</summary>
    public bool Create(int limit = DefaultLimit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "The word limit must be above zero.");
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT COUNT(*) FROM NamedSelections WHERE Kind = 'regression';";
        if (Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) return false;
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO NamedSelections (SelectionName, TextIdsJson, AddedWordsJson, CreatedUtc, UpdatedUtc, TimeLimitMode,
                Revision, Kind, RegressionWordLimit)
            VALUES ('regression', '[]', '[]', $now, $now, 'Estimated', 1, 'regression', $limit);
            """;
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        insert.Parameters.AddWithValue("$limit", limit);
        insert.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    /// <summary>Changes the word limit of the existing Regression Selection; false when the project has none.</summary>
    public bool SetLimit(int limit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "The word limit must be above zero.");
        using var connection = _database.OpenConnection();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE NamedSelections SET RegressionWordLimit = $limit WHERE Kind = 'regression';";
        update.Parameters.AddWithValue("$limit", limit);
        return update.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Stores one word, its form taken to NFD; a word already stored keeps its row and the call returns false. The
    /// Regression Selection must exist.
    /// </summary>
    public bool Add(RegressionWordRecord word)
    {
        ArgumentNullException.ThrowIfNull(word);
        var form = word.Word.Normalize(NormalizationForm.FormD);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO RegressionWords (Word, State, AddedSource, AddedBy, AddedUtc, AddedReason, SetAsideUtc,
                SetAsideReason, GrammarObjectsJson, ResultChangedUtc)
            SELECT $word, $state, $source, $by, $utc, $reason, $setUtc, $setReason, $objects, $changed
            WHERE EXISTS (SELECT 1 FROM NamedSelections WHERE Kind = 'regression')
            ON CONFLICT (Word) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$word", form);
        command.Parameters.AddWithValue("$state", word.State);
        command.Parameters.AddWithValue("$source", word.AddedSource);
        command.Parameters.AddWithValue("$by", word.AddedBy);
        command.Parameters.AddWithValue("$utc", word.AddedUtc);
        command.Parameters.AddWithValue("$reason", word.AddedReason);
        command.Parameters.AddWithValue("$setUtc", (object?)word.SetAsideUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("$setReason", (object?)word.SetAsideReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$objects", JsonSerializer.Serialize(word.GrammarObjects));
        command.Parameters.AddWithValue("$changed", (object?)word.ResultChangedUtc ?? DBNull.Value);
        return command.ExecuteNonQuery() == 1;
    }
}
