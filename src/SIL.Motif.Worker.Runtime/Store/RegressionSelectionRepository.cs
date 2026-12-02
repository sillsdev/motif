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
/// What one edit found and did. When <see cref="Missing"/>, <see cref="WrongState"/>, <see cref="OverLimit"/> or
/// <see cref="NotARaise"/> names something, the edit wrote nothing.
/// </summary>
/// <param name="Created">Whether the edit created the Regression Selection.</param>
/// <param name="Changed">The words the edit changed, in NFD, in the order given.</param>
/// <param name="Unchanged">The words an add found already stored.</param>
/// <param name="Missing">The words the edit needed but the Selection does not hold.</param>
/// <param name="WrongState">The words held in a state the edit cannot act on.</param>
/// <param name="ActiveCount">Active words after the edit.</param>
/// <param name="DormantCount">Dormant words after the edit.</param>
/// <param name="Limit">The word limit after the edit.</param>
/// <param name="SetAside">The words the edit set aside to make room under the limit.</param>
/// <param name="LimitRaisedFrom">The limit before the edit raised it; null when it did not.</param>
/// <param name="OverLimit">What the limit refused, when it did.</param>
/// <param name="NotARaise">The current limit, when a raise was asked for that does not exceed it.</param>
public sealed record RegressionEditResult(bool Created, IReadOnlyList<string> Changed, IReadOnlyList<string> Unchanged,
    IReadOnlyList<string> Missing, IReadOnlyList<string> WrongState, int ActiveCount, int DormantCount, int Limit,
    IReadOnlyList<string>? SetAside = null, int? LimitRaisedFrom = null, RegressionOverLimit? OverLimit = null, int? NotARaise = null)
{
    /// <summary>Whether the edit was refused and wrote nothing.</summary>
    public bool Refused => Missing.Count > 0 || WrongState.Count > 0 || OverLimit is not null || NotARaise is not null;
}

/// <summary>An edit the word limit refused: how far over it would go and the words to consider setting aside.</summary>
/// <param name="Limit">The limit that applied, after any raise the edit asked for.</param>
/// <param name="Needed">The Active count the edit would have left, which is the smallest limit that would allow it.</param>
/// <param name="Suggestions">Every Active word not already named, ranked, most suitable to set aside first.</param>
public sealed record RegressionOverLimit(int Limit, int Needed, IReadOnlyList<RegressionSuggestion> Suggestions)
{
    /// <summary>How many words over the limit the edit would leave.</summary>
    public int Over => Needed - Limit;
}

/// <summary>What an add or restore does about the word limit when it would pass it.</summary>
/// <param name="RaiseTo">A new limit to set in the same edit, or null.</param>
/// <param name="SetAside">Active words to set aside in the same edit, already NFD.</param>
public sealed record RegressionLimitPlan(int? RaiseTo, IReadOnlyList<string> SetAside);

/// <summary>One change a Proposal makes to the Regression Selection when it is Applied.</summary>
/// <param name="Word">The word, already NFD.</param>
/// <param name="Operation"><c>add</c>, <c>set-aside</c> or <c>remove</c>.</param>
/// <param name="Reason">Why, kept with the word.</param>
public sealed record ProposalWordChange(string Word, string Operation, string Reason);

/// <summary>One row of the record of word-limit changes.</summary>
public sealed record RegressionLimitEditRecord(long EditId, string Utc, string EditedBy, string Kind, int OldLimit, int NewLimit, string? Reason);

/// <summary>The recorded parse time of the Active words, from their latest finished measurement.</summary>
/// <param name="Active">Active words.</param>
/// <param name="Measured">Active words with a recorded parse time.</param>
/// <param name="MeanMilliseconds">The mean parse time of the measured words; null when none is measured.</param>
public sealed record RegressionMeasuredCost(int Active, int Measured, double? MeanMilliseconds);

/// <summary>Who made one edit, how, when and why; written with each changed word in the edit's transaction.</summary>
/// <param name="Operation"><c>add</c>, <c>set-aside</c>, <c>restore</c> or <c>remove</c>.</param>
/// <param name="By">The name the edit is made under.</param>
/// <param name="Kind"><c>person</c>, <c>lane</c> or <c>proposal</c>; a Proposal's edit names the Proposal in <paramref name="By"/>.</param>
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
    /// stored is left as it was and reported in <see cref="RegressionEditResult.Unchanged"/>. One transaction. An add that
    /// would pass the word limit is refused unless <paramref name="plan"/> raises the limit or sets words aside.
    /// </summary>
    public RegressionEditResult AddWords(IReadOnlyList<string> words, RegressionAudit audit, RegressionLimitPlan? plan = null) =>
        Edit(words, audit, createIfMissing: true, context =>
        {
            var fresh = words.Distinct(StringComparer.Ordinal).Where(word => !context.States.ContainsKey(word)).ToList();
            if (!ApplyLimit(context, fresh.Count, plan, audit)) return;
            foreach (var word in words)
            {
                if (context.States.ContainsKey(word)) { context.Unchanged.Add(word); continue; }
                Write(context.Connection, context.Transaction, """
                    INSERT INTO RegressionWords (Word, State, AddedSource, AddedBy, AddedUtc, AddedReason)
                    VALUES ($word, 'Active', $source, $by, $utc, $reason);
                    """, ("$word", word), ("$source", audit.Kind), ("$by", audit.By), ("$utc", audit.Utc), ("$reason", audit.Reason!));
                context.Changed.Add(word);
            }
        });

    /// <summary>Sets Active words (already NFD) aside as Dormant; the edit writes nothing when a word is not Active or not stored.</summary>
    public RegressionEditResult SetAsideWords(IReadOnlyList<string> words, RegressionAudit audit) =>
        Edit(words, audit, createIfMissing: false, context =>
        {
            Classify(words, context.States, "Active", context.Missing, context.Wrong);
            if (context.Missing.Count > 0 || context.Wrong.Count > 0) return;
            foreach (var word in words)
            {
                SetDormant(context, word, audit.Utc, audit.Reason!);
                context.Changed.Add(word);
            }
        });

    /// <summary>
    /// Returns Dormant words (already NFD) to Active; the edit writes nothing when a word is not Dormant or not stored, or
    /// when the restore would pass the word limit and <paramref name="plan"/> neither raises the limit nor sets words aside.
    /// </summary>
    public RegressionEditResult RestoreWords(IReadOnlyList<string> words, RegressionAudit audit, RegressionLimitPlan? plan = null) =>
        Edit(words, audit, createIfMissing: false, context =>
        {
            Classify(words, context.States, "Dormant", context.Missing, context.Wrong);
            if (context.Missing.Count > 0 || context.Wrong.Count > 0) return;
            if (!ApplyLimit(context, words.Count, plan, audit)) return;
            foreach (var word in words)
            {
                Write(context.Connection, context.Transaction,
                    "UPDATE RegressionWords SET State = 'Active', SetAsideUtc = NULL, SetAsideReason = NULL WHERE Word = $word;",
                    ("$word", word));
                context.Changed.Add(word);
            }
        });

    /// <summary>Deletes words (already NFD) in either state; the edit writes nothing when a word is not stored.</summary>
    public RegressionEditResult RemoveWords(IReadOnlyList<string> words, RegressionAudit audit) =>
        Edit(words, audit, createIfMissing: false, context =>
        {
            Classify(words, context.States, null, context.Missing, context.Wrong);
            if (context.Missing.Count > 0 || context.Wrong.Count > 0) return;
            foreach (var word in words)
            {
                Write(context.Connection, context.Transaction, "DELETE FROM RegressionWords WHERE Word = $word;", ("$word", word));
                context.Changed.Add(word);
            }
        });

    /// <summary>
    /// Carries out one Applied Proposal's lists in one transaction: removes, then set-asides, then adds, so the room the first two
    /// free counts toward the word limit. The adds are held to the word limit; <paramref name="plan"/> raises the
    /// limit or names more Active words to set aside, as an add does. Each word is recorded as the Proposal's, with its own reason;
    /// the edit writes nothing when a word is missing or in the wrong state, or when the limit is exceeded. With <paramref name="dryRun"/>
    /// the edit is judged exactly as it would be and nothing is written.
    /// </summary>
    public RegressionEditResult ApplyProposalWords(string proposalId, IReadOnlyList<ProposalWordChange> changes, string utc,
        RegressionLimitPlan? plan = null, bool dryRun = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(proposalId);
        ArgumentNullException.ThrowIfNull(changes);
        var audit = new RegressionAudit("add", proposalId, "proposal", $"Proposal {proposalId} adds words", utc);
        var adds = changes.Where(change => change.Operation == "add").ToList();
        return Edit([], audit, createIfMissing: adds.Count > 0, context =>
        {
            context.OwnEditRows = true;
            void Record(ProposalWordChange change) =>
                Write(context.Connection, context.Transaction,
                    "INSERT INTO RegressionEdits (Utc, EditedBy, Kind, Operation, Word, Reason) VALUES ($utc, $by, 'proposal', $operation, $word, $reason);",
                    ("$utc", utc), ("$by", proposalId), ("$operation", change.Operation), ("$word", change.Word), ("$reason", change.Reason));
            var removes = changes.Where(change => change.Operation == "remove").ToList();
            var setAsides = changes.Where(change => change.Operation == "set-aside").ToList();
            Classify(removes.Select(change => change.Word).ToList(), context.States, null, context.Missing, context.Wrong);
            Classify(setAsides.Select(change => change.Word).ToList(), context.States, "Active", context.Missing, context.Wrong);
            if (context.Missing.Count > 0 || context.Wrong.Count > 0) return;
            foreach (var change in removes)
            {
                Write(context.Connection, context.Transaction, "DELETE FROM RegressionWords WHERE Word = $word;", ("$word", change.Word));
                context.States.Remove(change.Word);
                Record(change);
                context.Changed.Add(change.Word);
            }
            foreach (var change in setAsides)
            {
                SetDormant(context, change.Word, utc, change.Reason);
                context.States[change.Word] = "Dormant";
                Record(change);
                context.Changed.Add(change.Word);
            }
            var fresh = adds.Select(change => change.Word).Distinct(StringComparer.Ordinal).Count(word => !context.States.ContainsKey(word));
            if (!ApplyLimit(context, fresh, plan, audit)) return;
            foreach (var change in adds)
            {
                if (context.States.ContainsKey(change.Word)) { context.Unchanged.Add(change.Word); continue; }
                Write(context.Connection, context.Transaction, """
                    INSERT INTO RegressionWords (Word, State, AddedSource, AddedBy, AddedUtc, AddedReason)
                    VALUES ($word, 'Active', 'proposal', $by, $utc, $reason);
                    """, ("$word", change.Word), ("$by", proposalId), ("$utc", utc), ("$reason", change.Reason));
                context.States[change.Word] = "Active";
                Record(change);
                context.Changed.Add(change.Word);
            }
        }, dryRun);
    }

    /// <summary>
    /// Sets the word limit of the existing Regression Selection, creating it first when the project has none, and records the
    /// change. Returns the limit before, or null when the limit is already <paramref name="limit"/> and nothing was written.
    /// </summary>
    public int? SetLimitRecorded(int limit, RegressionAudit audit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "The word limit must be above zero.");
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var previous = ReadLimit(connection, transaction);
        if (previous is null)
        {
            CreateSelection(connection, transaction, DefaultLimit);
            previous = DefaultLimit;
        }
        if (previous == limit)
        {
            transaction.Commit();
            return null;
        }
        Write(connection, transaction, "UPDATE NamedSelections SET RegressionWordLimit = $limit WHERE Kind = 'regression';", ("$limit", limit));
        RecordLimit(connection, transaction, audit, previous.Value, limit);
        transaction.Commit();
        return previous;
    }

    /// <summary>The record of word-limit changes, oldest first.</summary>
    public IReadOnlyList<RegressionLimitEditRecord> LimitHistory()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EditId, Utc, EditedBy, Kind, OldLimit, NewLimit, Reason FROM RegressionLimitEdits ORDER BY EditId;";
        var rows = new List<RegressionLimitEditRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new RegressionLimitEditRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        return rows;
    }

    /// <summary>
    /// The recorded parse time of each Active word's latest finished measurement in any stored Assessment, and the mean over
    /// the measured words. A word never measured has none and is not counted in the mean.
    /// </summary>
    public RegressionMeasuredCost MeasuredCost()
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        Write(connection, transaction, "CREATE TEMP TABLE IF NOT EXISTS RegressionCostForms (Form TEXT PRIMARY KEY, Word TEXT NOT NULL) WITHOUT ROWID;");
        Write(connection, transaction, "DELETE FROM RegressionCostForms;");
        var active = new List<string>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT Word FROM RegressionWords WHERE State = 'Active';";
            using var reader = read.ExecuteReader();
            while (reader.Read()) active.Add(reader.GetString(0));
        }
        foreach (var word in active)
            foreach (var form in new[] { word.Normalize(NormalizationForm.FormD), word.Normalize(NormalizationForm.FormC) }.Distinct(StringComparer.Ordinal))
                Write(connection, transaction, "INSERT OR IGNORE INTO RegressionCostForms (Form, Word) VALUES ($form, $word);", ("$form", form), ("$word", word));
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*), AVG(Milliseconds)
            FROM (
                SELECT forms.Word AS Word, aw.AssessedWordId AS Id, COALESCE(aw.ElapsedNs / 1000000.0, aw.ElapsedMs) AS Milliseconds
                FROM AssessedWords aw JOIN RegressionCostForms forms ON forms.Form = aw.Word
                WHERE aw.Outcome IN ('analysed', 'no-analysis') AND aw.IsIncomplete = 0
                    AND (aw.ElapsedNs IS NOT NULL OR aw.ElapsedMs IS NOT NULL))
            WHERE Id IN (SELECT MAX(latest.AssessedWordId) FROM AssessedWords latest
                JOIN RegressionCostForms f ON f.Form = latest.Word
                WHERE latest.Outcome IN ('analysed', 'no-analysis') AND latest.IsIncomplete = 0
                    AND (latest.ElapsedNs IS NOT NULL OR latest.ElapsedMs IS NOT NULL)
                GROUP BY f.Word);
            """;
        using var result = command.ExecuteReader();
        result.Read();
        var cost = new RegressionMeasuredCost(active.Count, result.GetInt32(0), result.IsDBNull(1) ? null : result.GetDouble(1));
        result.Close();
        transaction.Rollback();
        return cost;
    }

    private sealed class EditContext(SqliteConnection connection, SqliteTransaction transaction, Dictionary<string, string> states)
    {
        public SqliteConnection Connection { get; } = connection;
        public SqliteTransaction Transaction { get; } = transaction;
        public Dictionary<string, string> States { get; } = states;
        public List<string> Changed { get; } = [];
        public List<string> Unchanged { get; } = [];
        public List<string> Missing { get; } = [];
        public List<string> Wrong { get; } = [];
        public List<string> SetAside { get; } = [];
        public int? LimitRaisedFrom { get; set; }
        public int? NewLimit { get; set; }
        public RegressionOverLimit? OverLimit { get; set; }
        public int? NotARaise { get; set; }
        public bool OwnEditRows { get; set; }
    }

    private static int? ReadLimit(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT RegressionWordLimit FROM NamedSelections WHERE Kind = 'regression';";
        return read.ExecuteScalar() switch { null => null, DBNull => DefaultLimit, var value => Convert.ToInt32(value, CultureInfo.InvariantCulture) };
    }

    private static void CreateSelection(SqliteConnection connection, SqliteTransaction transaction, int limit) =>
        Write(connection, transaction, """
            INSERT INTO NamedSelections (SelectionName, TextIdsJson, AddedWordsJson, CreatedUtc, UpdatedUtc, TimeLimitMode,
                Revision, Kind, RegressionWordLimit)
            VALUES ('regression', '[]', '[]', $now, $now, 'Estimated', 1, 'regression', $limit);
            """, ("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)), ("$limit", limit));

    private static void RecordLimit(SqliteConnection connection, SqliteTransaction transaction, RegressionAudit audit, int oldLimit, int newLimit) =>
        Write(connection, transaction,
            "INSERT INTO RegressionLimitEdits (Utc, EditedBy, Kind, OldLimit, NewLimit, Reason) VALUES ($utc, $by, $kind, $old, $new, $reason);",
            ("$utc", audit.Utc), ("$by", audit.By), ("$kind", audit.Kind), ("$old", oldLimit), ("$new", newLimit),
            ("$reason", (object?)audit.Reason ?? DBNull.Value));

    private static void SetDormant(EditContext context, string word, string utc, string reason) =>
        Write(context.Connection, context.Transaction,
            "UPDATE RegressionWords SET State = 'Dormant', SetAsideUtc = $utc, SetAsideReason = $reason WHERE Word = $word;",
            ("$word", word), ("$utc", utc), ("$reason", reason));

    private static bool ApplyLimit(EditContext context, int growth, RegressionLimitPlan? plan, RegressionAudit audit)
    {
        var limit = ReadLimit(context.Connection, context.Transaction) ?? DefaultLimit;
        var named = (plan?.SetAside ?? []).Distinct(StringComparer.Ordinal).ToArray();
        Classify(named, context.States, "Active", context.Missing, context.Wrong);
        if (context.Missing.Count > 0 || context.Wrong.Count > 0) return false;
        if (plan?.RaiseTo is { } raise && raise <= limit)
        {
            context.NotARaise = limit;
            return false;
        }
        var active = context.States.Count(pair => pair.Value == "Active");
        var after = active - named.Length + growth;
        var effective = plan?.RaiseTo ?? limit;
        if (after > effective && after > active)
        {
            var remaining = ActiveWords(context).Where(word => !named.Contains(word.Word, StringComparer.Ordinal)).ToArray();
            context.OverLimit = new RegressionOverLimit(effective, after, RegressionSetAsideSuggestions.Rank(remaining));
            return false;
        }
        if (plan?.RaiseTo is { } to)
        {
            Write(context.Connection, context.Transaction,
                "UPDATE NamedSelections SET RegressionWordLimit = $limit WHERE Kind = 'regression';", ("$limit", to));
            RecordLimit(context.Connection, context.Transaction, audit, limit, to);
            context.LimitRaisedFrom = limit;
            context.NewLimit = to;
        }
        foreach (var word in named)
        {
            SetDormant(context, word, audit.Utc, $"Set aside to stay within the word limit: {audit.Reason ?? "restore"}");
            context.SetAside.Add(word);
        }
        return true;
    }

    private static List<RegressionWordRecord> ActiveWords(EditContext context)
    {
        using var read = context.Connection.CreateCommand();
        read.Transaction = context.Transaction;
        read.CommandText = """
            SELECT Word, State, AddedSource, AddedBy, AddedUtc, AddedReason, SetAsideUtc, SetAsideReason,
                GrammarObjectsJson, ResultChangedUtc, AnalysesDigest, ParseState, DerivedObjectsJson
            FROM RegressionWords WHERE State = 'Active';
            """;
        var words = new List<RegressionWordRecord>();
        using var reader = read.ExecuteReader();
        while (reader.Read())
            words.Add(new RegressionWordRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                JsonSerializer.Deserialize<string[]>(reader.GetString(8))!, reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetString(11),
                JsonSerializer.Deserialize<RegressionDerivedSource[]>(reader.GetString(12))!));
        return words;
    }

    private RegressionEditResult Edit(IReadOnlyList<string> words, RegressionAudit audit, bool createIfMissing, Action<EditContext> step,
        bool dryRun = false)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var created = false;
        var present = ReadLimit(connection, transaction) is not null;
        if (!present && createIfMissing)
        {
            CreateSelection(connection, transaction, DefaultLimit);
            created = true;
        }
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT Word, State FROM RegressionWords;";
            using var reader = read.ExecuteReader();
            while (reader.Read()) states[reader.GetString(0)] = reader.GetString(1);
        }
        var context = new EditContext(connection, transaction, states);
        step(context);
        if (context.Missing.Count > 0 || context.Wrong.Count > 0 || context.OverLimit is not null || context.NotARaise is not null)
        {
            transaction.Rollback();
            return new RegressionEditResult(false, [], [], context.Missing, context.Wrong, 0, 0, DefaultLimit,
                OverLimit: context.OverLimit, NotARaise: context.NotARaise);
        }
        foreach (var word in context.OwnEditRows ? (IEnumerable<string>)[] : context.Changed)
            Write(connection, transaction,
                "INSERT INTO RegressionEdits (Utc, EditedBy, Kind, Operation, Word, Reason) VALUES ($utc, $by, $kind, $operation, $word, $reason);",
                ("$utc", audit.Utc), ("$by", audit.By), ("$kind", audit.Kind), ("$operation", audit.Operation), ("$word", word),
                ("$reason", (object?)audit.Reason ?? DBNull.Value));
        foreach (var word in context.SetAside)
            Write(connection, transaction,
                "INSERT INTO RegressionEdits (Utc, EditedBy, Kind, Operation, Word, Reason) VALUES ($utc, $by, $kind, 'set-aside', $word, $reason);",
                ("$utc", audit.Utc), ("$by", audit.By), ("$kind", audit.Kind), ("$word", word),
                ("$reason", $"Set aside to stay within the word limit: {audit.Reason ?? "restore"}"));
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
        var limit = ReadLimit(connection, transaction) ?? DefaultLimit;
        if (dryRun) transaction.Rollback(); else transaction.Commit();
        return new RegressionEditResult(created, context.Changed, context.Unchanged, context.Missing, context.Wrong, active, dormant, limit,
            context.SetAside, context.LimitRaisedFrom);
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
