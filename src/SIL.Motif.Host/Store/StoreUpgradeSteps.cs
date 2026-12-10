using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>
/// One declared change to the project store, keyed on the <c>user_version</c> it produced. The upgrade copies authored
/// data into a new store; a step says which tables it added as authored or derived, and what a store older than
/// <see cref="To"/> needs done while it is carried.
/// </summary>
/// <param name="To">The schema version this step produced.</param>
/// <param name="Summary">What the step is, in one line, for the receipt and for a reader of the table.</param>
/// <param name="Authored">Tables this step added that hold authored work; carried, and never dropped.</param>
/// <param name="Derived">Tables this step added that hold recomputable results; dropped on upgrade (ADR 0023).</param>
/// <param name="ReadableFrom">Authored tables whose older rows cannot be read now; a store before <see cref="To"/> drops them.</param>
/// <param name="RewriteColumns">Adds or changes the columns copied for a table when the store is older than <see cref="To"/>.</param>
/// <param name="BeforeCopy">Runs once before any table is copied when the store is older than <see cref="To"/>, to refuse data the step cannot carry.</param>
/// <param name="AfterCopy">Runs once after the copy when the store is older than <see cref="To"/>.</param>
/// <param name="Changes">
/// Required. The computed tables of <see cref="StoreUpgradeSteps.KeepableComputed"/> whose shape or meaning this step changes, or
/// <c>[]</c> when it changes none; a store older than <see cref="To"/> drops them. A computed table no crossed step names, whose
/// definition is unchanged, is copied as it is.
/// </param>
internal sealed record StoreUpgradeStep(int To, string Summary, string[] Authored, string[] Derived, string[] Changes,
    string[]? ReadableFrom = null,
    StoreUpgradeStep.ColumnRewrite? RewriteColumns = null,
    Action<StoreUpgradeStep.Context>? AfterCopy = null,
    Action<StoreUpgradeStep.Context>? BeforeCopy = null)
{
    /// <summary>Adjusts the names and values copied for one table.</summary>
    internal delegate void ColumnRewrite(string table, HashSet<string> oldColumns, HashSet<string> newColumns,
        List<string> names, List<string> values);

    /// <summary>The open build transaction a step works in.</summary>
    internal sealed record Context(SqliteConnection Destination, SqliteTransaction Transaction,
        HashSet<string> OldTables, Dictionary<string, long> Carried);
}

/// <summary>What one upgrade does, worked out from the steps and the schema the store was at.</summary>
internal sealed class StoreUpgradePlan(int sourceSchema, IReadOnlyList<StoreUpgradeStep> crossed,
    string[] kept, HashSet<string> derived, bool carriesSummaries)
{
    /// <summary>The schema the store was at.</summary>
    public int SourceSchema { get; } = sourceSchema;
    /// <summary>The steps newer than the store, oldest first.</summary>
    public IReadOnlyList<StoreUpgradeStep> Crossed { get; } = crossed;
    /// <summary>The tables carried.</summary>
    public string[] Kept { get; } = kept;
    /// <summary>Whether Difference summaries are in a shape current code reads.</summary>
    public bool CarriesSummaries { get; } = carriesSummaries;

    /// <summary>Whether an old table is dropped.</summary>
    public bool IsDerived(string table) => !Kept.Contains(table, StringComparer.Ordinal) && derived.Contains(table);
}

/// <summary>
/// The ordered table of store upgrade steps. Every change to <see cref="MotifSchema.CurrentSchema"/> adds a step here,
/// and every table in the current schema is named by exactly one step as authored or derived; tests fail when either is missed.
/// </summary>
internal static class StoreUpgradeSteps
{
    /// <summary>The oldest schema the steps know; tables listed here predate step tracking.</summary>
    internal const int BaseSchema = 1;

    /// <summary>The Baseline tables: a closed group that references only itself and holds no schema version.</summary>
    internal static readonly string[] BaselineTables =
        ["Baselines", "BaselineSummaries", "BaselineTextReadIndex", "BaselineTextWordforms", "BaselineTextWords",
         "ProgressState", "ProgressTexts"];

    /// <summary>The Assessments a Baseline measured, with the rows only they use.</summary>
    internal static readonly string[] AssessmentTables =
        ["AssessmentInvocations", "Assessments", "AssessmentWordPayloads", "AssessmentWordSetBindings", "AssessedWords",
         "ParsedAnalyses", "AssessmentObjectTimings", "AssessmentPins", "BeforeAssessmentBinding",
         "PhonologyAssessmentBindings", "PhonologyAssessmentRows", "PhonologyAssessmentDependencies"];

    /// <summary>One computed group an upgrade may copy as it is.</summary>
    /// <param name="Name">The group, as a step's <see cref="StoreUpgradeStep.Changes"/> names its tables.</param>
    /// <param name="Tables">Its tables; kept together or not at all.</param>
    /// <param name="Requires">The group that must be kept too, or null.</param>
    /// <param name="Rows">For a table kept in part, the <c>WHERE</c> choosing the rows copied (old tables are in schema <c>old</c>).</param>
    internal sealed record KeepableGroup(string Name, string[] Tables, string? Requires,
        IReadOnlyDictionary<string, string> Rows);

    // Trial-made Assessments (ProposalId set) depend on dropped Jobs; keep only the rest.
    private const string KeptAssessmentIds = "(WITH RECURSIVE kept(id) AS (" +
        "SELECT AssessmentId FROM old.Assessments WHERE ProposalId IS NULL AND ReplacesAssessmentId IS NULL " +
        "UNION SELECT a.AssessmentId FROM old.Assessments a JOIN kept ON a.ReplacesAssessmentId = kept.id WHERE a.ProposalId IS NULL) " +
        "SELECT id FROM kept)";

    private const string KeptWordIds = "(SELECT AssessedWordId FROM old.AssessedWords WHERE AssessmentId IN " + KeptAssessmentIds + ")";

    private static string PayloadsOf(string column) =>
        $"SELECT {column} FROM old.AssessedWords WHERE {column} IS NOT NULL AND AssessmentId IN " + KeptAssessmentIds;

    /// <summary>The groups an upgrade copies as they are when nothing it crosses changes them.</summary>
    internal static IReadOnlyList<KeepableGroup> KeepableComputed { get; } =
    [
        new("Baseline", BaselineTables, null, new Dictionary<string, string>()),
        new("Assessments", AssessmentTables, "Baseline", new Dictionary<string, string>
        {
            ["AssessmentInvocations"] = "InvocationId IN (SELECT InvocationId FROM old.Assessments WHERE AssessmentId IN " + KeptAssessmentIds + ")",
            ["Assessments"] = "AssessmentId IN " + KeptAssessmentIds,
            ["AssessmentWordSetBindings"] = "AssessmentId IN " + KeptAssessmentIds + " AND OwnerAssessmentId IN " + KeptAssessmentIds,
            ["AssessedWords"] = "AssessmentId IN " + KeptAssessmentIds,
            ["ParsedAnalyses"] = "AssessedWordId IN " + KeptWordIds,
            ["AssessmentObjectTimings"] = "AssessmentId IN " + KeptAssessmentIds,
            ["AssessmentPins"] = "AssessmentId IN " + KeptAssessmentIds,
            ["BeforeAssessmentBinding"] = "AssessmentId IN " + KeptAssessmentIds,
            ["PhonologyAssessmentBindings"] = "AssessmentId IN " + KeptAssessmentIds,
            ["PhonologyAssessmentRows"] = "AssessmentId IN " + KeptAssessmentIds,
            ["PhonologyAssessmentDependencies"] = "AssessmentId IN " + KeptAssessmentIds,
            ["AssessmentWordPayloads"] = "Hash IN (" + string.Join(" UNION ", new[]
                { "MorphologyJson", "CorrectnessJson", "ReadingGradesJson", "AnalysisComparisonJson", "MissedApprovedJson" }
                .Select(PayloadsOf)) + ")",
        }),
    ];

    /// <summary>The <c>WHERE</c> that picks which rows of a computed table are copied, or null when it is copied whole.</summary>
    internal static string? KeptRows(string table) =>
        KeepableComputed.Select(group => group.Rows.GetValueOrDefault(table)).FirstOrDefault(rows => rows is not null);

    /// <summary>The names every step's <see cref="StoreUpgradeStep.Changes"/> may use.</summary>
    internal static IEnumerable<string> KeepableTables => KeepableComputed.SelectMany(group => group.Tables);

    /// <summary>What is wrong with the declarations of <paramref name="steps"/>: a step that left <c>Changes</c> out, or named a table no group keeps.</summary>
    internal static IReadOnlyList<string> Problems(IEnumerable<StoreUpgradeStep> steps)
    {
        var keepable = KeepableTables.ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var step in steps)
        {
            if (step.Changes is null) problems.Add($"Step {step.To} does not say whether it changes the Baseline or Assessment tables; give Changes, or [] for none.");
            else
                foreach (var table in step.Changes.Where(table => !keepable.Contains(table)))
                    problems.Add($"Step {step.To} names {table} in Changes, which no computed group keeps.");
        }
        return problems;
    }

    internal static readonly IReadOnlyList<StoreUpgradeStep> All =
    [
        new(BaseSchema, "Tables present before steps were recorded.",
            Changes: [], Authored: ["Corpora", "CorpusDocuments", "Proposals", "ProposalRevisions",
                "ProposalRationaleRevisions", "ProposalPictures",
                "Receipts", "NamedSelections", "DefaultSelection", "ParsimonySelection", "ReviewMarks", "ReadOccurrences",
                "PhonologyExampleSets", "PhonologyExampleSetRevisions", "PhonologyExamples", "ReviewReports", "Requests",
                "Hypotheses", "HypothesisProposals", "HypothesisTests", "StoreRelocations"],
            Derived: ["ActiveParse", "AssessedWords", "AssessmentInvocations", "AssessmentObjectTimings", "AssessmentPins",
                "AssessmentWordPayloads", "AssessmentWordSetBindings", "Assessments", "BeforeAssessmentBinding", "BaselineSummaries",
                "BaselineTextReadIndex", "BaselineTextWordforms", "BaselineTextWords", "Baselines", "CurrentParsimonyBundles",
                "GrammarChecks", "Jobs", "ParsedAnalyses", "ParserRefusals", "ParsimonyBuildClaims", "ParsimonyBundleReferences",
                "ParsimonyBundles", "ParsimonyFrozenViews", "ParsimonyReaderLeases",
                "SourceIndexState", "SourcePassages", "SourceWordforms", "SourceWordPlaces",
                "IndexedCorpusHeads", "IndexedCorpusGenerations", "IndexedCorpusDocuments", "IndexedCorpusShards",
                "IndexedCorpusForms", "IndexedCorpusOccurrences", "IndexedCorpusWeights", "IndexedCorpusShardWeights",
                "PendingChangeFits", "ProgressState", "ProgressTexts",
                "PhonologyAssessmentBindings", "PhonologyAssessmentDependencies", "PhonologyAssessmentRows",
                "ProposalDifferenceBuckets", "ProposalDifferenceCases", "ProposalDifferenceOccurrences",
                "Reports", "RetainedInvocationMembers", "RetainedInvocations",
                "query_snapshot", "query_forms", "query_stems", "query_uses", "query_objects",
                "ReviewReportCases", "ReviewReportMemberships", "ReviewReportEvents"]),
        new(56, "Difference summaries take their standalone shape (ADR 0021); older summaries are dropped.",
            Authored: ["ProposalDifferences"], Derived: [], Changes: [], ReadableFrom: ["ProposalDifferences"]),
        new(60, "A Named Selection's per-word limit counts parser work, not analysis attempts (x100).",
            Authored: [], Derived: [], Changes: [], RewriteColumns: RescalePerWordLimit),
        new(62, "A Proposal's Note becomes a Comment by a person with no recorded name; blank Notes are dropped.",
            Authored: ["ProposalComments"], Derived: [], Changes: [], AfterCopy: FoldNotesIntoComments),
        new(76, "Pinned Baselines and Assessments are derived and dropped, as for every other schema.",
            Authored: [], Derived: [], Changes: [.. BaselineTables, .. AssessmentTables]),
        new(77, "Coverage publication tables are derived and dropped; they are recomputed from a new Trial.",
            Authored: [], Derived: ["GrammarCoverageSegmentations", "GrammarCoverageMeasurements", "GrammarCoverageNoAnalysisRank"], Changes: []),
        new(78, "The Corpus Source index is read in place and is derived.", Authored: [], Derived: [], Changes: []),
        new(79, "Word type dispositions are authored judgements and are carried.",
            Authored: ["WordTypeDispositions"], Derived: [], Changes: []),
        new(80, "Corpus screen summaries are a history of past measurements and are carried.",
            Authored: ["CorpusScreenSummaries"], Derived: [], Changes: []),
        new(81, "The Regression Selection is an authored, curated word set and is carried.",
            Authored: ["RegressionWords"], Derived: [], Changes: [], BeforeCopy: RefuseSelectionNamedRegression),
        new(82, "The Regression Selection's edit history is authored and is carried.",
            Authored: ["RegressionEdits"], Derived: [], Changes: []),
        new(83, "A Regression Selection word's analyses digest, parse state and derived objects are authored with its record; the table is already carried, so the new columns take their defaults. The unused AppliedIndex table is dropped.",
            Authored: [], Derived: ["AppliedIndex"], Changes: []),
        new(84, "The parse lease lives in a lock file outside the store, so ActiveParse is gone and the Evaluate verbs can open it read-only.",
            Authored: [], Derived: [], Changes: []),
        new(85, "The Regression Selection's record of word-limit changes is authored and is carried; no Baseline or Assessment table changes.",
            Authored: ["RegressionLimitEdits"], Derived: [], Changes: []),
        new(86, "A Proposal's lists of Regression Selection words to add, set aside and remove, and the words it measures, are authored and are carried; the edit tables also accept a Proposal as the source of an edit.",
            Authored: ["ProposalRegressionWords"], Derived: [], Changes: []),
        new(87, "A Proposal records who created it; the column is new and an older row reads as no creator recorded.",
            Authored: [], Derived: [], Changes: []),
        new(88, "Answers about words the FieldWorks project does not hold are authored and are carried; the table is new and an older store holds none.",
            Authored: ["CorpusWordOpinions"], Derived: [], Changes: []),
        new(89, "A job's input and Dry Run text move to the new JobPayloads table, and a Trial job records its Proposal and sample kind in two new Jobs columns. Jobs are derived and are dropped, so a Trial, once rerun, is stored in the new shape.",
            Authored: [], Derived: ["JobPayloads"], Changes: []),
        new(90, "Backlog items, their labels and links are authored workflow data and are carried; the tables are new and an older store holds none.",
            Authored: ["BacklogItems", "BacklogLabels", "BacklogOwnerLabels", "BacklogLinks"], Derived: [], Changes: []),
        new(91, "A Named Selection gains the Texts it keeps out, in a new column; an older row reads as none excluded, and the table is carried as it is.",
            Authored: [], Derived: [], Changes: []),
        new(92, "The Regression Selection and the Proposal word lists that edited it are gone: a Trial measures the Affected Set, so their four tables are dropped.",
            Authored: [], Derived: ["RegressionWords", "RegressionEdits", "RegressionLimitEdits", "ProposalRegressionWords"], Changes: []),
    ];

    /// <summary>Every table the upgrade carries.</summary>
    internal static IEnumerable<string> AuthoredTables => All.SelectMany(step => step.Authored)
        .Except(All.SelectMany(step => step.Derived), StringComparer.Ordinal);

    /// <summary>Every table the upgrade drops.</summary>
    internal static IEnumerable<string> DerivedTables => All.SelectMany(step => step.Derived);

    /// <summary>Works out what an upgrade of a store at <paramref name="sourceSchema"/> does.</summary>
    /// <param name="sourceSchema">The schema the store was at.</param>
    /// <param name="firstSummarySchema">Overrides the first schema whose Difference summaries are readable, for tests.</param>
    internal static StoreUpgradePlan PlanFor(int sourceSchema, int? firstSummarySchema = null)
    {
        var unreadable = All.Where(step => step.ReadableFrom is not null)
            .Where(step => sourceSchema < (firstSummarySchema is { } first && step.To == 56 ? first : step.To))
            .SelectMany(step => step.ReadableFrom!).ToHashSet(StringComparer.Ordinal);
        var kept = AuthoredTables.Where(table => !unreadable.Contains(table)).ToArray();
        var derived = DerivedTables.Concat(unreadable).ToHashSet(StringComparer.Ordinal);
        var crossed = All.Where(step => step.To > sourceSchema).OrderBy(step => step.To).ToArray();
        return new StoreUpgradePlan(sourceSchema, crossed, kept, derived, !unreadable.Contains("ProposalDifferences"));
    }

    private static void RescalePerWordLimit(string table, HashSet<string> oldColumns, HashSet<string> newColumns,
        List<string> names, List<string> values)
    {
        // Before schema 60 a Named Selection's limit counted analysis attempts; it now counts parser work.
        if (table != "NamedSelections" || !oldColumns.Contains("PerWordStepLimit") ||
            !newColumns.Contains("PerWordParserWorkLimit") || oldColumns.Contains("PerWordParserWorkLimit")) return;
        names.Add(MotifStoreUpgrade.Quote("PerWordParserWorkLimit"));
        values.Add("CASE WHEN PerWordStepLimit IS NULL THEN NULL WHEN PerWordStepLimit <= 92233720368547758 THEN PerWordStepLimit * 100 " +
            "ELSE 9223372036854775807 END");
    }

    // A schema 61 Note becomes a Comment by a person with no recorded name; blank Notes are dropped.
    private static void FoldNotesIntoComments(StoreUpgradeStep.Context context)
    {
        var (destination, transaction, tables, carried) = context;
        if (!tables.Contains("Proposals") || tables.Contains("ProposalComments") ||
            !MotifStoreUpgrade.Columns(destination, "old", "Proposals", transaction).Contains("Note")) return;
        var notes = MotifStoreUpgrade.Scalar(destination, "SELECT COUNT(*) FROM old.Proposals WHERE Note IS NOT NULL AND trim(Note) <> '';", transaction);
        MotifStoreUpgrade.Execute(destination, "INSERT INTO main.ProposalComments (ProposalId, Kind, AuthorLabel, PersonName, Text, IntentDigest, CreatedUtc, EditedUtc) " +
            "SELECT ProposalId, 'standard', NULL, '', Note, NoteIntentDigest, COALESCE(NoteUpdatedUtc, strftime('%Y-%m-%dT%H:%M:%fZ','now')), NULL " +
            "FROM old.Proposals WHERE Note IS NOT NULL AND trim(Note) <> '' ORDER BY rowid;", transaction);
        carried["ProposalComments"] = MotifStoreUpgrade.Scalar(destination, "SELECT COUNT(*) FROM main.ProposalComments;", transaction);
        if (carried["ProposalComments"] != notes) throw new InvalidDataException(StoreUpgradeMessages.Format("CountChanged", "ProposalComments"));
    }

    // A Named Selection called 'regression' would fail the new name CHECK, so stop first with a clear message.
    private static void RefuseSelectionNamedRegression(StoreUpgradeStep.Context context)
    {
        var (destination, transaction, tables, _) = context;
        if (!tables.Contains("NamedSelections")) return;
        var columns = MotifStoreUpgrade.Columns(destination, "old", "NamedSelections", transaction);
        if (columns.Contains("Kind") || !columns.Contains("SelectionName")) return;
        if (MotifStoreUpgrade.Scalar(destination, "SELECT COUNT(*) FROM old.NamedSelections WHERE SelectionName = 'regression';", transaction) > 0)
            throw new InvalidDataException(StoreUpgradeMessages.Get("RegressionNameTaken"));
    }
}
