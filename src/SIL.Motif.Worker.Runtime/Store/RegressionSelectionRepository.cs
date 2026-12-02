using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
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
    string? ResultChangedUtc,
    string? AnalysesDigest = null,
    string ParseState = RegressionParseStates.NotMeasured,
    IReadOnlyList<RegressionDerivedSource>? DerivedObjects = null);

/// <summary>
/// What one edit found and did. When <see cref="Missing"/> or <see cref="WrongState"/> names a word, the edit wrote nothing.
/// </summary>
/// <param name="Created">Whether the edit created the Regression Selection.</param>
/// <param name="Changed">The words the edit changed, in NFD, in the order given.</param>
/// <param name="Unchanged">The words an add found already stored.</param>
/// <param name="Missing">The words the edit needed but the Selection does not hold.</param>
/// <param name="WrongState">The words held in a state the edit cannot act on.</param>
/// <param name="ActiveCount">Active words after the edit.</param>
/// <param name="DormantCount">Dormant words after the edit.</param>
/// <param name="Limit">The word limit.</param>
public sealed record RegressionEditResult(bool Created, IReadOnlyList<string> Changed, IReadOnlyList<string> Unchanged,
    IReadOnlyList<string> Missing, IReadOnlyList<string> WrongState, int ActiveCount, int DormantCount, int Limit)
{
    /// <summary>Whether the edit was refused and wrote nothing.</summary>
    public bool Refused => Missing.Count > 0 || WrongState.Count > 0;
}

/// <summary>Who made one edit, how, when and why; written with each changed word in the edit's transaction.</summary>
/// <param name="Operation"><c>add</c>, <c>set-aside</c>, <c>restore</c> or <c>remove</c>.</param>
/// <param name="By">The name the edit is made under.</param>
/// <param name="Kind"><c>person</c> or <c>lane</c>.</param>
/// <param name="Reason">Why; null for a restore.</param>
/// <param name="Utc">When, as round-trip UTC text.</param>
public sealed record RegressionAudit(string Operation, string By, string Kind, string? Reason, string Utc);

/// <summary>One row of the Regression Selection's edit history.</summary>
public sealed record RegressionEditRecord(long EditId, string Utc, string EditedBy, string Kind, string Operation, string Word,
    string? Reason);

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
                GrammarObjectsJson, ResultChangedUtc, AnalysesDigest, ParseState, DerivedObjectsJson
            FROM RegressionWords;
            """;
        var words = new List<RegressionWordRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            words.Add(new RegressionWordRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                JsonSerializer.Deserialize<string[]>(reader.GetString(8))!, reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetString(11),
                JsonSerializer.Deserialize<RegressionDerivedSource[]>(reader.GetString(12))!));
        words.Sort((left, right) => StringComparer.Ordinal.Compare(left.Word, right.Word));
        return new RegressionSelectionRecord(stored is DBNull ? DefaultLimit : Convert.ToInt32(stored, CultureInfo.InvariantCulture), words);
    }

    /// <summary>
    /// The edit history, oldest first; <paramref name="word"/> (taken to NFD) narrows it to one word. It is kept when a word is
    /// removed, so a removed word's reason is still here.
    /// </summary>
    public IReadOnlyList<RegressionEditRecord> History(string? word = null)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EditId, Utc, EditedBy, Kind, Operation, Word, Reason FROM RegressionEdits " +
            "WHERE $word IS NULL OR Word = $word ORDER BY EditId;";
        command.Parameters.AddWithValue("$word", word is null ? DBNull.Value : word.Normalize(NormalizationForm.FormD));
        var rows = new List<RegressionEditRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new RegressionEditRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        return rows;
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
                SetAsideReason, GrammarObjectsJson, ResultChangedUtc, AnalysesDigest, ParseState)
            SELECT $word, $state, $source, $by, $utc, $reason, $setUtc, $setReason, $objects, $changed, $digest, $parse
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
        command.Parameters.AddWithValue("$digest", (object?)word.AnalysesDigest ?? DBNull.Value);
        command.Parameters.AddWithValue("$parse", word.ParseState);
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Adds words (already NFD) as Active, creating the Regression Selection first when the project has none. A word already
    /// stored is left as it was and reported in <see cref="RegressionEditResult.Unchanged"/>. One transaction.
    /// </summary>
    public RegressionEditResult AddWords(IReadOnlyList<string> words, RegressionAudit audit) =>
        Edit(words, audit, createIfMissing: true, (connection, transaction, states, changed, unchanged, _, _) =>
        {
            foreach (var word in words)
            {
                if (states.ContainsKey(word)) { unchanged.Add(word); continue; }
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO RegressionWords (Word, State, AddedSource, AddedBy, AddedUtc, AddedReason)
                    VALUES ($word, 'Active', $source, $by, $utc, $reason);
                    """;
                insert.Parameters.AddWithValue("$word", word);
                insert.Parameters.AddWithValue("$source", audit.Kind);
                insert.Parameters.AddWithValue("$by", audit.By);
                insert.Parameters.AddWithValue("$utc", audit.Utc);
                insert.Parameters.AddWithValue("$reason", audit.Reason!);
                insert.ExecuteNonQuery();
                changed.Add(word);
            }
        });

    /// <summary>Sets Active words (already NFD) aside as Dormant; the edit writes nothing when a word is not Active or not stored.</summary>
    public RegressionEditResult SetAsideWords(IReadOnlyList<string> words, RegressionAudit audit) =>
        Edit(words, audit, createIfMissing: false, (connection, transaction, states, changed, _, missing, wrong) =>
        {
            Classify(words, states, "Active", missing, wrong);
            if (missing.Count > 0 || wrong.Count > 0) return;
            foreach (var word in words)
            {
                Write(connection, transaction,
                    "UPDATE RegressionWords SET State = 'Dormant', SetAsideUtc = $utc, SetAsideReason = $reason WHERE Word = $word;",
                    ("$word", word), ("$utc", audit.Utc), ("$reason", audit.Reason!));
                changed.Add(word);
            }
        });

    /// <summary>Returns Dormant words (already NFD) to Active; the edit writes nothing when a word is not Dormant or not stored.</summary>
    public RegressionEditResult RestoreWords(IReadOnlyList<string> words, RegressionAudit audit) =>
        Edit(words, audit, createIfMissing: false, (connection, transaction, states, changed, _, missing, wrong) =>
        {
            Classify(words, states, "Dormant", missing, wrong);
            if (missing.Count > 0 || wrong.Count > 0) return;
            foreach (var word in words)
            {
                Write(connection, transaction,
                    "UPDATE RegressionWords SET State = 'Active', SetAsideUtc = NULL, SetAsideReason = NULL WHERE Word = $word;",
                    ("$word", word));
                changed.Add(word);
            }
        });

    /// <summary>Deletes words (already NFD) in either state; the edit writes nothing when a word is not stored.</summary>
    public RegressionEditResult RemoveWords(IReadOnlyList<string> words, RegressionAudit audit) =>
        Edit(words, audit, createIfMissing: false, (connection, transaction, states, changed, _, missing, wrong) =>
        {
            Classify(words, states, null, missing, wrong);
            if (missing.Count > 0 || wrong.Count > 0) return;
            foreach (var word in words)
            {
                Write(connection, transaction, "DELETE FROM RegressionWords WHERE Word = $word;", ("$word", word));
                changed.Add(word);
            }
        });

    private delegate void EditStep(SqliteConnection connection, SqliteTransaction transaction,
        Dictionary<string, string> states, List<string> changed, List<string> unchanged, List<string> missing, List<string> wrong);

    private RegressionEditResult Edit(IReadOnlyList<string> words, RegressionAudit audit, bool createIfMissing, EditStep step)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var created = false;
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM NamedSelections WHERE Kind = 'regression';";
            var present = Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            if (!present && createIfMissing)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO NamedSelections (SelectionName, TextIdsJson, AddedWordsJson, CreatedUtc, UpdatedUtc, TimeLimitMode,
                        Revision, Kind, RegressionWordLimit)
                    VALUES ('regression', '[]', '[]', $now, $now, 'Estimated', 1, 'regression', $limit);
                    """;
                insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$limit", DefaultLimit);
                insert.ExecuteNonQuery();
                created = true;
            }
        }
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT Word, State FROM RegressionWords;";
            using var reader = read.ExecuteReader();
            while (reader.Read()) states[reader.GetString(0)] = reader.GetString(1);
        }
        var changed = new List<string>();
        var unchanged = new List<string>();
        var missing = new List<string>();
        var wrong = new List<string>();
        step(connection, transaction, states, changed, unchanged, missing, wrong);
        if (missing.Count > 0 || wrong.Count > 0)
        {
            transaction.Rollback();
            return new RegressionEditResult(false, [], [], missing, wrong, 0, 0, DefaultLimit);
        }
        foreach (var word in changed)
            Write(connection, transaction,
                "INSERT INTO RegressionEdits (Utc, EditedBy, Kind, Operation, Word, Reason) VALUES ($utc, $by, $kind, $operation, $word, $reason);",
                ("$utc", audit.Utc), ("$by", audit.By), ("$kind", audit.Kind), ("$operation", audit.Operation), ("$word", word),
                ("$reason", (object?)audit.Reason ?? DBNull.Value));
        var active = 0;
        var dormant = 0;
        using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = "SELECT State, COUNT(*) FROM RegressionWords GROUP BY State;";
            using var reader = count.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(0) == "Active") active = reader.GetInt32(1); else dormant = reader.GetInt32(1);
            }
        }
        var limit = DefaultLimit;
        using (var limitRead = connection.CreateCommand())
        {
            limitRead.Transaction = transaction;
            limitRead.CommandText = "SELECT RegressionWordLimit FROM NamedSelections WHERE Kind = 'regression';";
            if (limitRead.ExecuteScalar() is long stored) limit = checked((int)stored);
        }
        transaction.Commit();
        return new RegressionEditResult(created, changed, unchanged, missing, wrong, active, dormant, limit);
    }

    private static void Classify(IReadOnlyList<string> words, Dictionary<string, string> states, string? required,
        List<string> missing, List<string> wrong)
    {
        foreach (var word in words)
        {
            if (!states.TryGetValue(word, out var state)) missing.Add(word);
            else if (required is not null && state != required) wrong.Add(word);
        }
    }

    private static void Write(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Refreshes the record of each Regression Selection word that <paramref name="words"/> measured, inside the caller's
    /// transaction. A word the parser did not finish changes nothing. A finished word whose analyses digest matches the
    /// stored one keeps its objects and marker; one whose analyses differ, or that was never measured, takes the new
    /// objects, parse state and the marker <paramref name="nowUtc"/>. A word outside the Selection is ignored.
    /// </summary>
    internal static void RefreshMeasured(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<AssessedWord> words, string nowUtc)
    {
        using var any = connection.CreateCommand();
        any.Transaction = transaction;
        any.CommandText = "SELECT EXISTS (SELECT 1 FROM RegressionWords);";
        if (Convert.ToInt64(any.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return;
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT AnalysesDigest FROM RegressionWords WHERE Word = $word;";
        var readWord = read.Parameters.Add("$word", SqliteType.Text);
        using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """
            UPDATE RegressionWords SET GrammarObjectsJson = $objects, AnalysesDigest = $digest, ParseState = $parse,
                ResultChangedUtc = $now
            WHERE Word = $word;
            """;
        var writeWord = write.Parameters.Add("$word", SqliteType.Text);
        var objects = write.Parameters.Add("$objects", SqliteType.Text);
        var digest = write.Parameters.Add("$digest", SqliteType.Text);
        var parse = write.Parameters.Add("$parse", SqliteType.Text);
        write.Parameters.AddWithValue("$now", nowUtc);
        foreach (var word in words)
        {
            if (!RegressionGrammarObjects.IsFinished(word)) continue;
            var form = word.Word.Normalize(NormalizationForm.FormD);
            readWord.Value = form;
            var stored = read.ExecuteScalar();
            if (stored is null) continue;
            var current = RegressionGrammarObjects.DigestOf(word);
            if (stored is string previous && previous == current) continue;
            writeWord.Value = form;
            objects.Value = JsonSerializer.Serialize(RegressionGrammarObjects.Of(word));
            digest.Value = current;
            parse.Value = word.Analyses.Count == 0 ? RegressionParseStates.NoParse : RegressionParseStates.Parsed;
            write.ExecuteNonQuery();
        }
    }
}

/// <summary>Whether a Regression Selection word was measured, and whether the parser found an analysis.</summary>
public static class RegressionParseStates
{
    /// <summary>No Baseline parse has measured the word yet.</summary>
    public const string NotMeasured = "not-measured";

    /// <summary>The parser finished and found no analysis.</summary>
    public const string NoParse = "no-parse";

    /// <summary>The parser finished and found at least one analysis.</summary>
    public const string Parsed = "parsed";
}
