using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>Copies what Motif cannot make again from an older project store into a freshly created current one.</summary>
internal static class StoreCarry
{
    /// <summary>
    /// Everything a person or agent wrote and the history that cannot be measured again, parents before children; each
    /// table is copied by column name.
    /// </summary>
    internal static readonly string[] Carried =
    [
        "Proposals", "ProposalRevisions", "ProposalRationaleRevisions", "ProposalComments", "ProposalPictures", "Receipts",
        "ProposalDifferences", "ProposalDifferenceCases", "ProposalDifferenceOccurrences", "ProposalDifferenceBuckets",
        "BacklogItems", "BacklogLabels", "BacklogOwnerLabels", "BacklogLinks",
        "Hypotheses", "HypothesisProposals", "HypothesisTests",
        "CorpusWordOpinions", "ReviewMarks", "WordTypeDispositions", "Requests", "StoreRelocations",
        "NamedSelections", "DefaultSelection", "ParsimonySelection",
        "PhonologyExampleSets", "PhonologyExampleSetRevisions", "PhonologyExamples",
        "Corpora", "CorpusDocuments",
        "ReadOccurrences",
        // Counts over earlier grammars, which cannot be measured again.
        "GrammarCoverageSegmentations", "GrammarCoverageMeasurements", "GrammarCoverageNoAnalysisRank", "CorpusScreenSummaries",
    ];

    /// <summary>One-row tables whose authored columns are copied onto the row a fresh store already has.</summary>
    private static readonly (string Table, string[] Columns)[] OneRow =
    [
        ("MotifMetadata", ["CreatedUtc", "SetupSkippedUtc"]),
        ("MotifStoreIdentity", ["StoreId"]),
    ];

    /// <summary>Tables Motif makes again, each with what rebuilds it, so a wrong class shows in review.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Recomputable = Build(
        Group("Reindexing the Corpus from the project's texts", "IndexedCorpusGenerations", "IndexedCorpusHeads", "IndexedCorpusShards",
            "IndexedCorpusDocuments", "IndexedCorpusForms", "IndexedCorpusOccurrences", "IndexedCorpusShardWeights", "IndexedCorpusWeights"),
        Group("Re-reading the Source passages from the project", "SourceIndexState", "SourcePassages", "SourceWordforms", "SourceWordPlaces"),
        Group("Parsing the next Baseline; a refusal is found only by the capture it names", "ParserRefusals"),
        Group("Running a Trial or Baseline again, which makes the Assessments", "AssessmentInvocations", "Assessments", "AssessmentWordPayloads",
            "AssessmentWordSetBindings", "AssessedWords", "ParsedAnalyses", "AssessmentPins",
            "BeforeAssessmentBinding", "PhonologyAssessmentBindings", "PhonologyAssessmentRows", "PhonologyAssessmentDependencies",
            "GrammarChecks", "PendingChangeFits"),
        Group("Trial export bindings, the only Reports written, which name the dropped Trial Jobs; a Trial writes them again", "Reports"),
        Group("Jobs are queued again and a Baseline is recaptured by the next command that needs one", "Jobs", "JobPayloads", "Baselines",
            "BaselineSummaries", "BaselineTextWords", "BaselineTextWordforms", "BaselineTextReadIndex", "ProgressState", "ProgressTexts",
            "RetainedInvocations", "RetainedInvocationMembers"),
        Group("A Trial of a live Proposal builds its review report again; a closed Proposal's is evicted by design", "ReviewReports",
            "ReviewReportCases", "ReviewReportMemberships", "ReviewReportEvents"),
        Group("Building the Parsimony bundles again from the Assessments", "ParsimonyBundles", "ParsimonyFrozenViews", "ParsimonyBundleReferences",
            "ParsimonyReaderLeases", "ParsimonyBuildClaims", "CurrentParsimonyBundles"),
        Group("Rebuilding the query snapshot from the project", "query_snapshot", "query_forms", "query_stems", "query_uses", "query_objects"));

    /// <summary>Columns of a carried table that a fresh store no longer has and the upgrade drops on purpose, with why.</summary>
    internal static readonly IReadOnlyDictionary<string, string> DroppedColumns = new Dictionary<string, string>(StringComparer.Ordinal);

    private static (string Rebuilds, string[] Tables) Group(string rebuilds, params string[] tables) => (rebuilds, tables);

    private static Dictionary<string, string> Build(params (string Rebuilds, string[] Tables)[] groups) =>
        groups.SelectMany(group => group.Tables.Select(table => (table, group.Rebuilds)))
            .ToDictionary(pair => pair.table, pair => pair.Rebuilds, StringComparer.Ordinal);

    /// <summary>Every table this upgrade accounts for, whether it copies it or lets it be recomputed.</summary>
    internal static IEnumerable<string> Classified => Carried.Concat(OneRow.Select(row => row.Table)).Concat(Recomputable.Keys);

    /// <summary>The tables the notice does not list as dropped.</summary>
    internal static IReadOnlyCollection<string> KeptTables => [.. Carried, .. OneRow.Select(row => row.Table)];

    /// <summary>
    /// Copies each carried table by column name and returns the rows kept per table. A table or column the old store lacks
    /// takes the new default. Throws, naming the table and why, when a row cannot be carried.
    /// </summary>
    internal static IReadOnlyDictionary<string, long>? Copy(SqliteConnection target, string oldStore)
    {
        var kept = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var attach = target.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS old; PRAGMA defer_foreign_keys = ON;";
            attach.Parameters.AddWithValue("$path", new Uri(oldStore).AbsoluteUri + "?mode=ro");
            attach.ExecuteNonQuery();
        }
        foreach (var table in Carried)
        {
            var old = Columns(target, "old", table);
            if (old.Count == 0) continue;
            var current = Columns(target, "main", table);
            if (current.Count == 0)
            {
                if (Count(target, "old", table) > 0) throw Refusal(table, "the current schema no longer has this table");
                continue;
            }
            RefuseLostColumns(target, table, old.Where(column => !current.Contains(column)));
            var shared = current.Where(old.Contains).ToArray();
            if (shared.Length == 0) continue;
            kept[table] = CopyTable(target, table, shared);
        }
        foreach (var (table, columns) in OneRow) CopyOneRow(target, table, columns);
        try { StoreCarryDeclarations.Write(target); }
        catch (Exception exception) when (exception is SqliteException or JsonException or InvalidOperationException
            or KeyNotFoundException)
        { throw Refusal("the Trials' declarations", exception.Message, exception); }
        CheckForeignKeys(target);
        return kept;
    }

    // SQLite moves the values itself: one Receipt can outgrow the whole memory budget.
    private static long CopyTable(SqliteConnection target, string table, string[] shared)
    {
        var list = string.Join(", ", shared.Select(column => "\"" + column + "\""));
        var expected = Count(target, "old", table);
        using var insert = target.CreateCommand();
        insert.CommandText = $"INSERT INTO main.\"{table}\" ({list}) SELECT {list} FROM old.\"{table}\";";
        long rows;
        try { rows = insert.ExecuteNonQuery(); }
        catch (SqliteException exception) { throw Refusal(table, exception.Message, exception); }
        if (rows != expected)
            throw Refusal(table, $"{expected} rows in the old store but {rows} carried");
        return rows;
    }

    private static void CopyOneRow(SqliteConnection target, string table, string[] columns)
    {
        var old = Columns(target, "old", table);
        var shared = columns.Where(old.Contains).Where(Columns(target, "main", table).Contains).ToArray();
        if (shared.Length == 0) return;
        var list = string.Join(", ", shared.Select(column => "\"" + column + "\""));
        using var read = target.CreateCommand();
        read.CommandText = $"SELECT {list} FROM old.\"{table}\" LIMIT 1;";
        using var reader = read.ExecuteReader();
        if (!reader.Read()) return;
        using var update = target.CreateCommand();
        var exists = Count(target, "main", table) > 0;
        update.CommandText = exists
            ? $"UPDATE \"{table}\" SET {string.Join(", ", shared.Select((column, i) => $"\"{column}\" = $p{i}"))};"
            : $"INSERT INTO \"{table}\" ({list}) VALUES ({string.Join(", ", shared.Select((_, i) => "$p" + i))});";
        for (var i = 0; i < shared.Length; i++) update.Parameters.AddWithValue("$p" + i, reader.GetValue(i));
        try { update.ExecuteNonQuery(); }
        catch (SqliteException exception) { throw Refusal(table, exception.Message, exception); }
    }

    private static void RefuseLostColumns(SqliteConnection target, string table, IEnumerable<string> lost)
    {
        foreach (var column in lost)
        {
            if (DroppedColumns.ContainsKey(table + "." + column)) continue;
            using var command = target.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM old.\"{table}\" WHERE \"{column}\" IS NOT NULL;";
            if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
                throw Refusal(table, $"the column {column} holds values and the current schema no longer has it");
        }
    }

    private static void CheckForeignKeys(SqliteConnection target)
    {
        using var check = target.CreateCommand();
        check.CommandText = "PRAGMA main.foreign_key_check;";
        using var reader = check.ExecuteReader();
        if (reader.Read())
            throw Refusal(reader.GetString(0), $"a row points at {reader.GetString(2)}, which the old store does not hold");
    }

    private static InvalidDataException Refusal(string table, string reason, Exception? inner = null) =>
        new($"The upgrade cannot carry {table}: {reason}. The old store is unchanged.", inner);

    private static long Count(SqliteConnection connection, string schema, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {schema}.\"{table}\";";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static List<string> Columns(SqliteConnection connection, string schema, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table, $schema);";
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$schema", schema);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }
}
