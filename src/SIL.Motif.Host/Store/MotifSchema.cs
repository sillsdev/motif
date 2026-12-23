using SIL.Motif.Host;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host.Store;

/// <summary>Owns the single, current SQLite schema for Motif's paired project database.</summary>
/// <remarks>
/// A project store uses this shape after an upgrade has carried its authored data forward.
/// Computed data is recreated when needed.
/// </remarks>
public static class MotifSchema
{
    private static volatile SchemaObject[]? _validatedReadSchema;

    /// <summary>SQLite application identifier written to Motif-owned databases.</summary>
    public const int ApplicationId = 0x4D4F5446;

    /// <summary>A condition on Proposals that holds while one is open: a Draft, or a Proposal not yet decided.</summary>
    public const string OpenProposalSql =
        "(DraftName IS NOT NULL OR Status NOT IN ('applied', 'rejected', 'superseded', 'withdrawn'))";

    /// <summary>The author label of what Motif itself writes onto a Proposal.</summary>
    public const string SystemAuthorLabel = "Motif";

    /// <summary>The schema generation this assembly creates and requires.</summary>
    public const int CurrentSchema = 97;

    /// <summary>The worker version an open at the given schema ceiling requires.</summary>
    internal static Version MinimumWorkerVersion(int schema) => schema is >= 1 and <= CurrentSchema
        ? new Version(0, 1)
        : throw new NotSupportedException($"Motif schema {schema} is not known to this worker.");

    /// <summary>Builds every table, index and the identity row for a brand-new database, in one step.</summary>
    internal static void Create(
        SqliteConnection connection, SqliteTransaction? transaction, ProjectLocator project,
        TimeProvider? timeProvider = null)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = IndexedCorpusDdl + SourceIndexDdl + MetadataDdl + CorpusDdl + GrammarCoverageDdl + ProposalWorkflowDdl + SelectionDdl + AssessmentDdl + JobDdl +
                BaselineDdl + BaselineTextWordsDdl + BaselineTextReadIndexDdl + ProgressDdl + RetainedInvocationDdl + ParsimonyBundleDdl + ParsimonyBundleLifetimeDdl +
                GrammarCheckDdl + PendingChangeFitDdl + ReviewMarkDdl + WordLayerDdl +
                ReadOccurrenceDdl + ParserRefusalDdl + ProposalDifferenceDdl + PhonologyExampleDdl +
                PhonologyAssessmentDdl + BeforeAssessmentBindingDdl + ReviewReportDdl + RequestDdl + HypothesisDdl + QueryDdl + StoreRelocationDdl + WordTypeDispositionDdl + CorpusScreenSummaryDdl + BacklogDdl + StoreIdentityDdl;
            command.ExecuteNonQuery();
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO MotifMetadata
                (Id, FullFwDataPath, FieldWorksProjectIdentity, MinimumWorkerVersion, CreatedUtc)
            VALUES (1, $path, $identity, $version, $created);
            """;
        insert.Parameters.AddWithValue("$path", project.FullFwDataPath);
        insert.Parameters.AddWithValue("$identity", project.FieldWorksProjectIdentity);
        insert.Parameters.AddWithValue("$version", MinimumWorkerVersion(CurrentSchema).ToString());
        insert.Parameters.AddWithValue("$created",
            (timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture));
        insert.ExecuteNonQuery();
        InsertStoreId(connection, transaction);
    }

    /// <summary>
    /// The optional table holding the random id of one store file. It is not part of any schema generation: a store
    /// made before it existed gains it on its next writable open, so no upgrade (which drops derived data) is needed.
    /// </summary>
    internal const string StoreIdentityDdl = """
        CREATE TABLE IF NOT EXISTS MotifStoreIdentity (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            StoreId TEXT NOT NULL
        );

        """;

    private static void InsertStoreId(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO MotifStoreIdentity (Id, StoreId) VALUES (1, $id);";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Gives a store opened for writing its id if it has none; the id is then never changed. A store that is busy,
    /// locked or read-only for the moment is left without one and the open continues, as it did before the id existed.
    /// </summary>
    internal static void EnsureStoreId(SqliteConnection connection)
    {
        try { EnsureStoreIdCore(connection); }
        catch (SqliteException exception) when (SqliteConnections.IsBusy(exception) || exception.SqliteErrorCode == 8) { }
    }

    private static void EnsureStoreIdCore(SqliteConnection connection)
    {
        using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MotifStoreIdentity';";
            if (Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
            {
                probe.CommandText = "SELECT COUNT(*) FROM MotifStoreIdentity;";
                if (Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture) == 1) return;
            }
        }
        // A held write lock should cost a second at most, not the connection's usual patience.
        Run(connection, "BEGIN IMMEDIATE;", timeoutSeconds: 1);
        try
        {
            Run(connection, StoreIdentityDdl);
            InsertStoreId(connection, null);
            Run(connection, "COMMIT;");
        }
        catch
        {
            try { Run(connection, "ROLLBACK;"); }
            catch (SqliteException) { }
            throw;
        }
    }

    private static void Run(SqliteConnection connection, string sql, int? timeoutSeconds = null)
    {
        using var command = connection.CreateCommand();
        if (timeoutSeconds is { } seconds) command.CommandTimeout = seconds;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private sealed record SchemaObject(string Type, string Name, string TableName, string? Sql);

    internal static void ValidateReadSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        var objects = new List<SchemaObject>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema ORDER BY type, name;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                objects.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        // Every shape check depends only on the DDL observed in this read snapshot.
        if (_validatedReadSchema is { } validated && objects.SequenceEqual(validated)) return;
        ValidateSchema(connection, transaction);
        _validatedReadSchema = objects.ToArray();
    }

    /// <summary>Validates that an existing database has exactly the current schema's shape.</summary>
    internal static void ValidateSchema(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var expectedTables = new HashSet<string>(StringComparer.Ordinal)
        {
            "MotifMetadata", "Corpora", "CorpusDocuments", "GrammarCoverageSegmentations",
            "GrammarCoverageMeasurements", "GrammarCoverageNoAnalysisRank", "Assessments", "AssessedWords", "AssessmentWordPayloads", "AssessmentWordSetBindings", "AssessmentInvocations",
            "ParsedAnalyses", "AssessmentPins", "Proposals", "ProposalRevisions",
            "ResultLayers", "Morphs", "Judgements", "WordResults",
            "ProposalRationaleRevisions", "ProposalComments", "ProposalPictures",
            "Receipts", "Reports", "Jobs", "JobPayloads", "Baselines", "RetainedInvocations",
            "RetainedInvocationMembers", "NamedSelections", "CorpusWordOpinions", "DefaultSelection", "ParsimonySelection",
            "BaselineSummaries", "BaselineTextWords", "BaselineTextWordforms", "BaselineTextReadIndex", "ProgressState", "ProgressTexts", "GrammarChecks", "PendingChangeFits", "ReviewMarks",
            "ReadOccurrences", "ParserRefusals", "ParsimonyBundles", "ParsimonyBundleReferences",
            "ParsimonyFrozenViews", "ParsimonyReaderLeases", "ParsimonyBuildClaims", "CurrentParsimonyBundles",
            "ProposalDifferences", "ProposalDifferenceCases", "ProposalDifferenceOccurrences", "ProposalDifferenceBuckets",
            "ReviewReports", "ReviewReportCases", "ReviewReportMemberships", "ReviewReportEvents",
            "PhonologyExampleSets", "PhonologyExampleSetRevisions", "PhonologyExamples",
            "PhonologyAssessmentBindings", "PhonologyAssessmentRows", "PhonologyAssessmentDependencies", "BeforeAssessmentBinding",
            "Requests", "Hypotheses", "HypothesisProposals", "HypothesisTests", "StoreRelocations", "WordTypeDispositions", "CorpusScreenSummaries",
            "BacklogItems", "BacklogLabels", "BacklogOwnerLabels", "BacklogLinks",
            "SourceIndexState", "SourcePassages", "SourceWordforms", "SourceWordPlaces",
            "IndexedCorpusHeads", "IndexedCorpusGenerations", "IndexedCorpusDocuments", "IndexedCorpusShards",
            "IndexedCorpusForms", "IndexedCorpusOccurrences", "IndexedCorpusWeights", "IndexedCorpusShardWeights",
            "query_snapshot", "query_forms", "query_stems", "query_uses", "query_objects"
        };
        var expectedIndexes = new HashSet<string>(StringComparer.Ordinal)
        {
            "IX_AssessedWords_Assessment", "IX_AssessedWords_Word", "IX_ParsedAnalyses_Word", "IX_AssessmentWordSetBindings_Owner",
            "IX_AssessedWords_MorphologyJson", "IX_AssessedWords_CorrectnessJson", "IX_AssessedWords_ReadingGradesJson",
            "IX_AssessedWords_AnalysisComparisonJson", "IX_AssessedWords_MissedApprovedJson",
            "IX_Jobs_Lineage_Attempt", "IX_Jobs_Status_Updated", "IX_Jobs_Lease", "IX_Jobs_QueueOrder",
            "IX_Proposals_DraftName", "IX_Proposals_OpenRole", "IX_ProposalRationaleRevisions_Proposal",
            "IX_ProposalComments_Proposal", "IX_ProposalPictures_Proposal", "IX_Assessments_Proposal", "IX_Assessments_Kind",
            "IX_Assessments_BaseAssessmentId", "IX_Assessments_SelectionWordsPayload",
            "IX_Assessments_ScopePayload", "IX_Assessments_WorkDeltaPayload", "IX_Assessments_LayerId", "IX_ResultLayers_Base",
            "IX_RetainedInvocations_Project", "IX_RetainedInvocations_SelectionDescriptorPayload",
            "IX_RetainedInvocations_ScopePayload", "IX_RetainedInvocationMembers_Assessment",
            "IX_ParsimonyBundles_ProjectCreated", "IX_ParsimonyReaderLeases_BundleExpiry",
            "IX_ParsimonyBuildClaims_Project", "IX_GrammarChecks_Project", "IX_GrammarChecks_Proposal",
            "IX_ProposalDifferences_ProposalText", "IX_ProposalDifferenceOccurrences_Order", "IX_ProposalDifferenceBuckets_Bucket",
            "IX_ReviewReports_ProjectManifest", "IX_ReviewReportCases_Order", "IX_ReviewReportMemberships_Cell",
            "IX_ReviewReportEvents_PayloadHash",
            "IX_PhonologyExampleSets_Name", "IX_PhonologyExampleSetRevisions_SetRevision",
            "IX_PhonologyExamples_RevisionExampleId", "IX_Requests_Status",
            "IX_Hypotheses_Shape", "IX_Hypotheses_Seq", "IX_Hypotheses_StatusSeq", "IX_HypothesisProposals_Proposal",
            "IX_WordTypeDispositions_Current", "IX_WordTypeDispositions_History", "IX_WordTypeDispositions_Category",
            "IX_CorpusScreenSummaries_Key", "IX_CorpusScreenSummaries_Taken",
            "IX_BacklogItems_Seq", "IX_BacklogItems_Parent", "IX_BacklogOwnerLabels_Label", "IX_BacklogLinks_Owner", "IX_BacklogLinks_Ref",
            "IX_IndexedCorpusOccurrences_Form", "IX_IndexedCorpusOccurrences_Anchor",
            "IX_IndexedCorpusDocuments_Shard", "IX_IndexedCorpusShards_Stage"
        };
        var expectedTriggers = new HashSet<string>(StringComparer.Ordinal)
        {
            "TR_PhonologyExampleSets_NameImmutable",
            "TR_PhonologyExampleSetRevisions_ImmutableUpdate",
            "TR_PhonologyExampleSetRevisions_ImmutableDelete",
            "TR_PhonologyExamples_Complete",
            "TR_PhonologyExamples_ImmutableUpdate",
            "TR_PhonologyExamples_ImmutableDelete"
        };

        var hasStoreIdentity = false;
        using (var objects = connection.CreateCommand())
        {
            objects.Transaction = transaction;
            objects.CommandText = "SELECT type, name FROM sqlite_master " +
                "WHERE name NOT LIKE 'sqlite_%' AND type IN ('table', 'index', 'view', 'trigger');";
            using var reader = objects.ExecuteReader();
            while (reader.Read())
            {
                var type = reader.GetString(0);
                var name = reader.GetString(1);
                if (type == "table" && name == "MotifStoreIdentity")
                {
                    hasStoreIdentity = true;
                    continue;
                }
                if ((type == "table" && expectedTables.Contains(name)) ||
                    (type == "index" && expectedIndexes.Contains(name)) ||
                    (type == "trigger" && expectedTriggers.Contains(name)))
                    continue;
                throw new InvalidDataException($"Motif schema contains unexpected {type} {name}.");
            }
        }

        foreach (var table in expectedTables)
            ValidateTable(connection, transaction, table, ColumnsFor(table), ForeignKeysFor(table));
        if (hasStoreIdentity)
            ValidateTable(connection, transaction, "MotifStoreIdentity", ColumnsFor("MotifStoreIdentity"), ForeignKeysFor("MotifStoreIdentity"));
        foreach (var index in expectedIndexes)
            ValidateIndex(connection, transaction, index, IndexColumnsFor(index));
        foreach (var trigger in expectedTriggers)
            ValidateTrigger(connection, transaction, trigger);
    }

    private static void ThrowInjectedStorageFault(SqliteConnection connection)
    {
        if (TestPoints.StorageUnavailable.Value is { } target &&
            string.Equals(MachineScope.FullPath(target), MachineScope.FullPath(connection.DataSource), HostPaths.Comparison))
            throw new SqliteException("disk I/O error", 10);
    }

    internal static (ProjectLocator Project, Version MinimumWorkerVersion) ReadMetadata(
        SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        try
        {
            ThrowInjectedStorageFault(connection);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM MotifMetadata;";
            if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
                throw new InvalidDataException("Motif database metadata must contain exactly one identity row.");

            command.CommandText = "SELECT FullFwDataPath, FieldWorksProjectIdentity, MinimumWorkerVersion FROM MotifMetadata WHERE Id = 1;";
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                throw new InvalidDataException("Motif database metadata is missing its identity row.");

            var path = reader.GetString(0);
            var identity = reader.GetString(1);
            if (!Version.TryParse(reader.GetString(2), out var minimum))
                throw new InvalidDataException("Motif database metadata has an invalid minimum worker version.");
            return (new ProjectLocator(path, identity), minimum);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            throw new InvalidDataException("Motif database metadata is corrupt.", exception);
        }
        catch (SqliteException exception) when (SqliteConnections.IsStorageUnavailableCode(exception.SqliteErrorCode))
        {
            throw new IOException("Motif database metadata could not be read: storage is unavailable.", exception);
        }
        catch (Exception exception) when (
            exception is FormatException or ArgumentException or InvalidOperationException or
            InvalidCastException)
        {
            throw new InvalidDataException("Motif database metadata is corrupt.", exception);
        }
    }

    private static void ValidateTable(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table,
        IReadOnlyList<ColumnShape> expectedColumns,
        IReadOnlyList<ForeignKeyShape> expectedForeignKeys)
    {
        var actual = ReadColumns(connection, transaction, table);
        if (!MatchesColumns(actual, expectedColumns))
            throw new InvalidDataException($"Motif table {table} does not match its registered schema.");

        ValidateForeignKeys(connection, transaction, table, expectedForeignKeys);
        ValidateTableInvariant(connection, transaction, table);
    }

    private static List<ColumnShape> ReadColumns(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name, type, \"notnull\", dflt_value, pk " +
            "FROM pragma_table_info($table) ORDER BY cid;";
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var actual = new List<ColumnShape>();
        while (reader.Read())
        {
            actual.Add(new ColumnShape(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2) != 0,
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt32(4)));
        }
        return actual;
    }

    private static bool MatchesColumns(IReadOnlyList<ColumnShape> actual, IReadOnlyList<ColumnShape> expected) =>
        actual.Count == expected.Count && !actual.Where((column, index) => !column.Matches(expected[index])).Any();

    private static void ValidateTableInvariant(SqliteConnection connection, SqliteTransaction? transaction, string table)
    {
        var requiredSql = table switch
        {
            "MotifMetadata" or "MotifStoreIdentity" or "DefaultSelection" or "ParsimonySelection" => "CHECK (Id = 1)",
            "AssessedWords" => "AUTOINCREMENT",
            "RetainedInvocationMembers" => "UNIQUE (AssessmentId)",
            "ReadOccurrences" => "CHECK (WordIndex >= 0)",
            "ProposalRationaleRevisions" or "ProposalComments" or "ProposalPictures" or "WordTypeDispositions" or "CorpusScreenSummaries" or "BacklogLinks" or "ResultLayers" => "AUTOINCREMENT",
            "WordResults" => "WITHOUT ROWID",
            _ => null
        };
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $table;";
        command.Parameters.AddWithValue("$table", table);
        var sql = command.ExecuteScalar() as string;
        if (sql is null || (requiredSql is not null && sql.IndexOf(requiredSql, StringComparison.OrdinalIgnoreCase) < 0))
            throw new InvalidDataException($"Motif table {table} is missing a required invariant.");
        if (table == "Jobs")
        {
            foreach (var invariant in new[] { "CHECK (Attempt > 0)", "CHECK (CancellationRequested IN (0, 1))",
                "CHECK (Version >= 0)", "CHECK (DryRunPublished IN (0, 1))" })
                if (sql.IndexOf(invariant, StringComparison.OrdinalIgnoreCase) < 0)
                    throw new InvalidDataException($"Motif table {table} is missing a required invariant.");
        }
        if (table == "AssessedWords" && sql.IndexOf("CHECK (IsIncomplete IN (0, 1))", StringComparison.OrdinalIgnoreCase) < 0)
            throw new InvalidDataException($"Motif table {table} is missing a required invariant.");
        if (table == "Assessments")
        {
            var expected = AssessmentDdl[AssessmentDdl.IndexOf("CHECK ((SubjectKind", StringComparison.Ordinal)..];
            expected = expected[..expected.IndexOf(";", StringComparison.Ordinal)];
            if (!sql.Contains(expected.Trim(), StringComparison.Ordinal))
                throw new InvalidDataException("The Assessment subject branch constraints are invalid.");
        }
        var requiredInvariants = table switch
        {
            "SourceIndexState" or "SourceWordforms" => new[] { "SourceId TEXT COLLATE NOCASE NOT NULL" },
            "SourcePassages" => new[] { "SourceId TEXT COLLATE NOCASE NOT NULL", "CHECK (TotalPlaces >= 0 AND EligiblePlaces BETWEEN 0 AND TotalPlaces)" },
            "SourceWordPlaces" => new[] { "SourceId TEXT COLLATE NOCASE NOT NULL", "CHECK (Ordinal >= 0)", "UNIQUE (SourceId, PassageId, Anchor)" },
            "GrammarCoverageNoAnalysisRank" => new[] { "WITHOUT ROWID" },
            "IndexedCorpusGenerations" => new[] { "CHECK (Published IN (0, 1))", "CHECK (ProjectionValid IN (0, 1))" },
            "IndexedCorpusDocuments" => new[] { "UNIQUE (Generation, DocumentId)" },
            "IndexedCorpusForms" => new[] { "FormKey TEXT NOT NULL UNIQUE" },
            "IndexedCorpusOccurrences" => new[] { "CHECK (ByteOffset > 0)", "CHECK (ByteLength > 0)" },
            "IndexedCorpusShardWeights" or "IndexedCorpusWeights" => new[] { "CHECK (Frequency > 0)" },
            "PhonologyAssessmentBindings" => new[] { "UNIQUE (AssessmentId, RevisionId)" },
            "PhonologyAssessmentRows" => new[] { "CHECK (Ordinal >= 0)", "PRIMARY KEY (AssessmentId, Ordinal)",
                "UNIQUE (AssessmentId, ExampleId)", "FOREIGN KEY (AssessmentId, RevisionId)",
                "FOREIGN KEY (RevisionId, Ordinal, ExampleId)" },
            "PhonologyAssessmentDependencies" => new[] { "CHECK (Ordinal >= 0)", "UNIQUE (AssessmentId, Path)",
                "PRIMARY KEY (AssessmentId, Ordinal)" },
            "PhonologyExampleSets" => new[]
                { "FOREIGN KEY (SetId, CurrentRevisionId)", "DEFERRABLE INITIALLY DEFERRED" },
            "PhonologyExampleSetRevisions" => new[]
                { "CHECK (RevisionNumber > 0)", "CHECK (ExampleCount BETWEEN 1 AND 500)", "UNIQUE (SetId, RevisionId)" },
            "PhonologyExamples" => new[]
                { "CHECK (Ordinal >= 0)", "PRIMARY KEY (RevisionId, Ordinal)", "UNIQUE (RevisionId, ExampleId)", "UNIQUE (RevisionId, Ordinal, ExampleId)" },
            _ => []
        };
        foreach (var invariant in requiredInvariants)
            if (sql.IndexOf(invariant, StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidDataException($"Motif table {table} is missing a required invariant.");
    }

    private static void ValidateTrigger(SqliteConnection connection, SqliteTransaction? transaction, string trigger)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = $trigger;";
        command.Parameters.AddWithValue("$trigger", trigger);
        var sql = command.ExecuteScalar() as string;
        if (sql is null || !sql.Contains("RAISE(ABORT", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Motif trigger {trigger} is missing its immutability invariant.");
    }

    private static void ValidateIndex(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string index,
        IReadOnlyList<string> expectedColumns)
    {
        using var list = connection.CreateCommand();
        list.Transaction = transaction;
        list.CommandText = "SELECT \"unique\" FROM pragma_index_list($table) WHERE name = $index;";
        list.Parameters.AddWithValue("$table", IndexTableFor(index));
        list.Parameters.AddWithValue("$index", index);
        var unique = Convert.ToInt32(list.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
        if (unique != IsUniqueIndex(index))
            throw new InvalidDataException($"Motif index {index} has an unexpected uniqueness constraint.");

        using var columns = connection.CreateCommand();
        columns.Transaction = transaction;
        columns.CommandText = "SELECT name FROM pragma_index_info($index) ORDER BY seqno;";
        columns.Parameters.AddWithValue("$index", index);
        using var reader = columns.ExecuteReader();
        var actual = new List<string>();
        while (reader.Read()) actual.Add(reader.GetString(0));
        reader.Dispose();
        if (!actual.SequenceEqual(expectedColumns, StringComparer.Ordinal))
            throw new InvalidDataException($"Motif index {index} does not match its registered schema.");

        using var details = connection.CreateCommand();
        details.Transaction = transaction;
        details.CommandText = "SELECT origin, partial FROM pragma_index_list($table) WHERE name = $index;";
        details.Parameters.AddWithValue("$table", IndexTableFor(index));
        details.Parameters.AddWithValue("$index", index);
        using var detailReader = details.ExecuteReader();
        if (!detailReader.Read() || !StringComparer.Ordinal.Equals(detailReader.GetString(0), "c") ||
            (detailReader.GetInt32(1) != 0) != IsPartialIndex(index))
            throw new InvalidDataException($"Motif index {index} has unexpected registration details.");
    }

    private static void ValidateForeignKeys(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table,
        IReadOnlyList<ForeignKeyShape> expected)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT \"table\", \"from\", \"to\", on_update, on_delete, match " +
            "FROM pragma_foreign_key_list($table) ORDER BY id, seq;";
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var actual = new List<ForeignKeyShape>();
        while (reader.Read())
            actual.Add(new ForeignKeyShape(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException($"Motif table {table} has an unexpected foreign-key shape.");
    }

    private static string IndexTableFor(string index) => index switch
    {
        "IX_IndexedCorpusOccurrences_Form" or "IX_IndexedCorpusOccurrences_Anchor" => "IndexedCorpusOccurrences",
        "IX_IndexedCorpusDocuments_Shard" => "IndexedCorpusDocuments",
        "IX_IndexedCorpusShards_Stage" => "IndexedCorpusShards",
        "IX_AssessedWords_Assessment" or "IX_AssessedWords_Word" or "IX_AssessedWords_MorphologyJson" or
            "IX_AssessedWords_CorrectnessJson" or "IX_AssessedWords_ReadingGradesJson" or
            "IX_AssessedWords_AnalysisComparisonJson" or "IX_AssessedWords_MissedApprovedJson" => "AssessedWords",
        "IX_ParsedAnalyses_Word" => "ParsedAnalyses",
        "IX_AssessmentWordSetBindings_Owner" => "AssessmentWordSetBindings",
        "IX_Jobs_Lineage_Attempt" or "IX_Jobs_Status_Updated" or "IX_Jobs_Lease" or "IX_Jobs_QueueOrder" => "Jobs",
        "IX_Proposals_DraftName" or "IX_Proposals_OpenRole" => "Proposals",
        "IX_ProposalRationaleRevisions_Proposal" => "ProposalRationaleRevisions",
        "IX_ProposalComments_Proposal" => "ProposalComments",
        "IX_ProposalPictures_Proposal" => "ProposalPictures",
        "IX_Assessments_Proposal" or "IX_Assessments_Kind" or "IX_Assessments_BaseAssessmentId" or
            "IX_Assessments_SelectionWordsPayload" or "IX_Assessments_ScopePayload" or "IX_Assessments_WorkDeltaPayload" or
            "IX_Assessments_LayerId" => "Assessments",
        "IX_ResultLayers_Base" => "ResultLayers",
        "IX_RetainedInvocations_Project" or "IX_RetainedInvocations_SelectionDescriptorPayload"
            or "IX_RetainedInvocations_ScopePayload" => "RetainedInvocations",
        "IX_RetainedInvocationMembers_Assessment" => "RetainedInvocationMembers",
        "IX_ParsimonyBundles_ProjectCreated" => "ParsimonyBundles",
        "IX_ParsimonyReaderLeases_BundleExpiry" => "ParsimonyReaderLeases",
        "IX_ParsimonyBuildClaims_Project" => "ParsimonyBuildClaims",
        "IX_GrammarChecks_Project" or "IX_GrammarChecks_Proposal" => "GrammarChecks",
        "IX_ReviewReports_ProjectManifest" => "ReviewReports",
        "IX_ReviewReportCases_Order" => "ReviewReportCases",
        "IX_ReviewReportMemberships_Cell" => "ReviewReportMemberships",
        "IX_ReviewReportEvents_PayloadHash" => "ReviewReportEvents",
        "IX_ProposalDifferences_ProposalText" => "ProposalDifferences",
        "IX_ProposalDifferenceOccurrences_Order" => "ProposalDifferenceOccurrences",
        "IX_ProposalDifferenceBuckets_Bucket" => "ProposalDifferenceBuckets",
        "IX_PhonologyExampleSets_Name" => "PhonologyExampleSets",
        "IX_PhonologyExampleSetRevisions_SetRevision" => "PhonologyExampleSetRevisions",
        "IX_PhonologyExamples_RevisionExampleId" => "PhonologyExamples",
        "IX_Requests_Status" => "Requests",
        "IX_Hypotheses_Shape" or "IX_Hypotheses_Seq" or "IX_Hypotheses_StatusSeq" => "Hypotheses",
        "IX_HypothesisProposals_Proposal" => "HypothesisProposals",
        "IX_WordTypeDispositions_Current" or "IX_WordTypeDispositions_History" or "IX_WordTypeDispositions_Category" => "WordTypeDispositions",
        "IX_CorpusScreenSummaries_Key" or "IX_CorpusScreenSummaries_Taken" => "CorpusScreenSummaries",
        "IX_BacklogItems_Seq" or "IX_BacklogItems_Parent" => "BacklogItems",
        "IX_BacklogOwnerLabels_Label" => "BacklogOwnerLabels",
        "IX_BacklogLinks_Owner" or "IX_BacklogLinks_Ref" => "BacklogLinks",
        _ => throw new InvalidDataException($"Motif index {index} is not registered.")
    };

    private static bool IsUniqueIndex(string index) => index is "IX_Jobs_Lineage_Attempt" or
        "IX_Proposals_DraftName" or "IX_Proposals_OpenRole" or "IX_GrammarChecks_Project" or "IX_GrammarChecks_Proposal" or
        "IX_PhonologyExampleSets_Name" or "IX_PhonologyExampleSetRevisions_SetRevision" or "IX_PhonologyExamples_RevisionExampleId" or
        "IX_ProposalDifferences_ProposalText" or "IX_ReviewReports_ProjectManifest" or "IX_IndexedCorpusOccurrences_Anchor" or
        "IX_WordTypeDispositions_Current" or "IX_CorpusScreenSummaries_Key";

    private static bool IsPartialIndex(string index) => index is "IX_WordTypeDispositions_Current" or
        "IX_WordTypeDispositions_Category" or "IX_Proposals_OpenRole" or "IX_GrammarChecks_Project" or
        "IX_GrammarChecks_Proposal" or "IX_AssessedWords_MorphologyJson" or "IX_AssessedWords_CorrectnessJson" or
        "IX_AssessedWords_ReadingGradesJson" or "IX_AssessedWords_AnalysisComparisonJson" or "IX_AssessedWords_MissedApprovedJson" or
        "IX_Assessments_BaseAssessmentId" or "IX_Assessments_SelectionWordsPayload" or
        "IX_Assessments_ScopePayload" or "IX_Assessments_WorkDeltaPayload" or "IX_ReviewReportEvents_PayloadHash" or
        "IX_Assessments_LayerId" or "IX_ResultLayers_Base"
            or "IX_RetainedInvocations_SelectionDescriptorPayload" or "IX_RetainedInvocations_ScopePayload";

    private static IReadOnlyList<string> IndexColumnsFor(string index) => index switch
    {
        "IX_AssessedWords_Assessment" => ["AssessmentId"],
        "IX_AssessedWords_Word" => ["AssessmentId", "Word"],
        "IX_AssessedWords_MorphologyJson" => ["MorphologyJson"],
        "IX_AssessedWords_CorrectnessJson" => ["CorrectnessJson"],
        "IX_AssessedWords_ReadingGradesJson" => ["ReadingGradesJson"],
        "IX_AssessedWords_AnalysisComparisonJson" => ["AnalysisComparisonJson"],
        "IX_AssessedWords_MissedApprovedJson" => ["MissedApprovedJson"],
        "IX_ParsedAnalyses_Word" => ["AssessedWordId"],
        "IX_AssessmentWordSetBindings_Owner" => ["OwnerAssessmentId"],
        "IX_Jobs_Lineage_Attempt" => ["LineageId", "Attempt"],
        "IX_Jobs_Status_Updated" => ["Status", "UpdatedUtc"],
        "IX_Jobs_Lease" => ["Status", "LeaseUntilUtc"],
        "IX_Jobs_QueueOrder" => ["QueueOrder"],
        "IX_Proposals_DraftName" => ["DraftName"],
        "IX_Proposals_OpenRole" => ["Role"],
        "IX_ProposalRationaleRevisions_Proposal" => ["ProposalId", "RevisionId"],
        "IX_ProposalComments_Proposal" => ["ProposalId", "CommentId"],
        "IX_ProposalPictures_Proposal" => ["ProposalId", "PictureId"],
        "IX_Assessments_Proposal" => ["ProposalId"],
        "IX_Assessments_Kind" => ["Kind"],
        "IX_Assessments_BaseAssessmentId" => ["BaseAssessmentId"],
        "IX_Assessments_SelectionWordsPayload" => ["SelectionWordsPayload"],
        "IX_Assessments_ScopePayload" => ["ScopePayload"],
        "IX_Assessments_WorkDeltaPayload" => ["WorkDeltaPayload"],
        "IX_Assessments_LayerId" => ["LayerId"],
        "IX_ResultLayers_Base" => ["BaseLayerId"],
        "IX_RetainedInvocations_Project" => ["ProjectKey"],
        "IX_RetainedInvocations_SelectionDescriptorPayload" => ["SelectionDescriptorPayload"],
        "IX_RetainedInvocations_ScopePayload" => ["ScopePayload"],
        "IX_RetainedInvocationMembers_Assessment" => ["AssessmentId"],
        "IX_ParsimonyBundles_ProjectCreated" => ["ProjectKey", "CreatedUtc"],
        "IX_ParsimonyReaderLeases_BundleExpiry" => ["BundleId", "ExpiresUtc"],
        "IX_ParsimonyBuildClaims_Project" => ["ProjectKey"],
        "IX_GrammarChecks_Project" => ["BaselineToken"],
        "IX_GrammarChecks_Proposal" => ["BaselineToken", "ProposalId", "IntentDigest"],
        "IX_ReviewReports_ProjectManifest" => ["ProjectKey", "ManifestDigest"],
        "IX_ReviewReportCases_Order" => ["ReportId", "WordSort", "WritingSystemSort", "CaseKey"],
        "IX_ReviewReportMemberships_Cell" => ["ReportId", "Role", "SetId", "CellId", "CaseKey", "Ordinal"],
        "IX_ReviewReportEvents_PayloadHash" => ["PayloadHash"],
        "IX_ProposalDifferences_ProposalText" => ["ProposalId", "TextId", "Reference"],
        "IX_ProposalDifferenceOccurrences_Order" => ["DifferenceId", "TextId", "LineNumber", "OccurrenceIndex"],
        "IX_ProposalDifferenceBuckets_Bucket" => ["DifferenceId", "Bucket", "CaseKey"],
        "IX_PhonologyExampleSets_Name" => ["Name"],
        "IX_PhonologyExampleSetRevisions_SetRevision" => ["SetId", "RevisionNumber"],
        "IX_PhonologyExamples_RevisionExampleId" => ["RevisionId", "ExampleId"],
        "IX_Requests_Status" => ["Status", "CreatedUtc"],
        "IX_IndexedCorpusOccurrences_Form" => ["FormId", "ShardId", "Ordinal"],
        "IX_IndexedCorpusOccurrences_Anchor" => ["ShardId", "Segment", "Word"],
        "IX_IndexedCorpusDocuments_Shard" => ["ShardId"],
        "IX_IndexedCorpusShards_Stage" => ["StageGeneration"],
        "IX_Hypotheses_Shape" => ["ChangeText", "Environment", "HostClass", "Slot"],
        "IX_Hypotheses_Seq" => ["Seq"],
        "IX_Hypotheses_StatusSeq" => ["Status", "Seq"],
        "IX_HypothesisProposals_Proposal" => ["ProposalId"],
        "IX_WordTypeDispositions_Current" => ["FormKey"],
        "IX_WordTypeDispositions_History" => ["FormKey", "DispositionId"],
        "IX_WordTypeDispositions_Category" => ["Category", "FormKey"],
        "IX_CorpusScreenSummaries_Key" => ["GrammarKind", "GrammarDigest", "CorpusDigest", "Backend", "ParserIdentity"],
        "IX_CorpusScreenSummaries_Taken" => ["TakenUtc"],
        "IX_BacklogItems_Seq" => ["Seq"],
        "IX_BacklogItems_Parent" => ["ParentId", "Position"],
        "IX_BacklogOwnerLabels_Label" => ["Label"],
        "IX_BacklogLinks_Owner" => ["OwnerId", "Kind"],
        "IX_BacklogLinks_Ref" => ["Kind", "Ref"],
        _ => throw new InvalidDataException($"Motif index {index} is not registered.")
    };

    private static IReadOnlyList<ForeignKeyShape> ForeignKeysFor(string table) => table switch
    {
        "SourceWordPlaces" => [new("SourceWordforms", "SourceId", "SourceId", "NO ACTION", "NO ACTION", "NONE"), new("SourceWordforms", "WordformKey", "WordformKey", "NO ACTION", "NO ACTION", "NONE"),
            new("SourcePassages", "SourceId", "SourceId", "NO ACTION", "NO ACTION", "NONE"), new("SourcePassages", "PassageId", "PassageId", "NO ACTION", "NO ACTION", "NONE")],
        "BeforeAssessmentBinding" => [new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE")],
        "GrammarCoverageNoAnalysisRank" =>
            [new("GrammarCoverageMeasurements", "StampId", "StampId", "NO ACTION", "CASCADE", "NONE")],
        "CorpusDocuments" => [new("Corpora", "CorpusId", "CorpusId", "NO ACTION", "NO ACTION", "NONE")],
        "PhonologyAssessmentBindings" => [new("PhonologyExampleSetRevisions", "RevisionId", "RevisionId", "NO ACTION", "NO ACTION", "NONE"),
            new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE")],
        "PhonologyAssessmentRows" => [new("PhonologyExamples", "RevisionId", "RevisionId", "NO ACTION", "NO ACTION", "NONE"),
            new("PhonologyExamples", "Ordinal", "Ordinal", "NO ACTION", "NO ACTION", "NONE"),
            new("PhonologyExamples", "ExampleId", "ExampleId", "NO ACTION", "NO ACTION", "NONE"),
            new("PhonologyAssessmentBindings", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE"),
            new("PhonologyAssessmentBindings", "RevisionId", "RevisionId", "NO ACTION", "NO ACTION", "NONE")],
        "PhonologyAssessmentDependencies" => [new("PhonologyAssessmentBindings", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE")],
        "ResultLayers" => [new("ResultLayers", "BaseLayerId", "LayerId", "NO ACTION", "NO ACTION", "NONE")],
        "WordResults" => [new("Judgements", "JudgementId", "JudgementId", "NO ACTION", "NO ACTION", "NONE"),
            new("ResultLayers", "LayerId", "LayerId", "NO ACTION", "NO ACTION", "NONE")],
        "Assessments" => [new("ResultLayers", "LayerId", "LayerId", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "WorkDeltaPayload", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "ScopePayload", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "SelectionWordsPayload", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("Assessments", "BaseAssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE"),
            new("Assessments", "ReplacesAssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentInvocations", "InvocationId", "InvocationId", "NO ACTION", "NO ACTION", "NONE"),
            new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "RetainedInvocations" => [new("AssessmentWordPayloads", "ScopePayload", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "SelectionDescriptorPayload", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentInvocations", "ArtifactInvocationId", "InvocationId", "NO ACTION", "NO ACTION", "NONE")],
        "RetainedInvocationMembers" => [new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE"),
            new("RetainedInvocations", "InvocationId", "InvocationId", "NO ACTION", "NO ACTION", "NONE")],
        "DefaultSelection" or "ParsimonySelection" =>
            [new("NamedSelections", "SelectionName", "SelectionName", "NO ACTION", "NO ACTION", "NONE")],
        "BaselineSummaries" => [new("Baselines", "ProjectKey", "ProjectKey", "NO ACTION", "NO ACTION", "NONE")],
        "BaselineTextWords" => [new("Baselines", "ProjectKey", "ProjectKey", "NO ACTION", "NO ACTION", "NONE")],
        "BaselineTextWordforms" => [new("Baselines", "ProjectKey", "ProjectKey", "NO ACTION", "NO ACTION", "NONE")],
        "BaselineTextReadIndex" => [new("Baselines", "ProjectKey", "ProjectKey", "NO ACTION", "NO ACTION", "NONE")],
        "AssessmentWordSetBindings" => [new("Assessments", "OwnerAssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE"),
            new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE")],
        "IndexedCorpusHeads" => [new("IndexedCorpusGenerations", "Generation", "Id", "NO ACTION", "NO ACTION", "NONE")],
        "IndexedCorpusDocuments" => [new("IndexedCorpusShards", "ShardId", "Id", "NO ACTION", "NO ACTION", "NONE"),
            new("IndexedCorpusGenerations", "Generation", "Id", "NO ACTION", "CASCADE", "NONE")],
        "IndexedCorpusShards" => [new("IndexedCorpusGenerations", "StageGeneration", "Id", "NO ACTION", "NO ACTION", "NONE")],
        "IndexedCorpusOccurrences" => [new("IndexedCorpusForms", "FormId", "Id", "NO ACTION", "NO ACTION", "NONE"),
            new("IndexedCorpusShards", "ShardId", "Id", "NO ACTION", "CASCADE", "NONE")],
        "IndexedCorpusWeights" => [new("IndexedCorpusForms", "FormId", "Id", "NO ACTION", "NO ACTION", "NONE"),
            new("IndexedCorpusGenerations", "Generation", "Id", "NO ACTION", "CASCADE", "NONE")],
        "IndexedCorpusShardWeights" => [new("IndexedCorpusForms", "FormId", "Id", "NO ACTION", "NO ACTION", "NONE"),
            new("IndexedCorpusShards", "ShardId", "Id", "NO ACTION", "CASCADE", "NONE")],
        "AssessedWords" => [new("AssessmentWordPayloads", "MissedApprovedJson", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "AnalysisComparisonJson", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "ReadingGradesJson", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "CorrectnessJson", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("AssessmentWordPayloads", "MorphologyJson", "Hash", "NO ACTION", "NO ACTION", "NONE"),
            new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE")],
        "ParsedAnalyses" => [new("AssessedWords", "AssessedWordId", "AssessedWordId", "NO ACTION", "NO ACTION", "NONE")],
        "AssessmentPins" => [new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE")],
        "ParsimonyBundleReferences" => [new("ParsimonyBundles", "BundleId", "BundleId", "NO ACTION", "CASCADE", "NONE")],
        "ParsimonyFrozenViews" => [new("ParsimonyBundles", "BundleId", "BundleId", "NO ACTION", "CASCADE", "NONE")],
        "ParsimonyReaderLeases" => [new("ParsimonyBundles", "BundleId", "BundleId", "NO ACTION", "CASCADE", "NONE")],
        "CurrentParsimonyBundles" => [new("ParsimonyBundles", "BundleId", "BundleId", "NO ACTION", "CASCADE", "NONE")],
        "JobPayloads" => [new("Jobs", "JobId", "JobId", "NO ACTION", "CASCADE", "NONE")],
        "ProposalRevisions" => [new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "ProposalRationaleRevisions" or "ProposalComments" =>
            [new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "ProposalPictures" => [new("ProposalComments", "CommentId", "CommentId", "NO ACTION", "NO ACTION", "NONE"),
            new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "ReviewReports" => [new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "ReviewReportCases" or "ReviewReportMemberships" =>
            [new("ReviewReports", "ReportId", "ReportId", "NO ACTION", "CASCADE", "NONE")],
        "ReviewReportEvents" =>
            [new("AssessmentWordPayloads", "PayloadHash", "Hash", "NO ACTION", "NO ACTION", "NONE"),
                new("ReviewReports", "ReportId", "ReportId", "NO ACTION", "CASCADE", "NONE")],
        "ProposalDifferences" => [new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "ProposalDifferenceCases" => [new("ProposalDifferences", "DifferenceId", "DifferenceId", "NO ACTION", "CASCADE", "NONE")],
        "ProposalDifferenceOccurrences" => [new("ProposalDifferences", "DifferenceId", "DifferenceId", "NO ACTION", "CASCADE", "NONE")],
        "ProposalDifferenceBuckets" => [new("ProposalDifferences", "DifferenceId", "DifferenceId", "NO ACTION", "CASCADE", "NONE")],
        "Receipts" => [new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "Reports" => [new("Assessments", "AssessmentId", "AssessmentId", "NO ACTION", "NO ACTION", "NONE"),
            new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE")],
        "PhonologyExampleSets" => [new("PhonologyExampleSetRevisions", "SetId", "SetId", "NO ACTION", "NO ACTION", "NONE"),
            new("PhonologyExampleSetRevisions", "CurrentRevisionId", "RevisionId", "NO ACTION", "NO ACTION", "NONE")],
        "PhonologyExampleSetRevisions" => [new("Proposals", "ProposalId", "ProposalId", "NO ACTION", "NO ACTION", "NONE"),
            new("PhonologyExampleSets", "SetId", "SetId", "NO ACTION", "NO ACTION", "NONE")],
        "PhonologyExamples" => [new("PhonologyExampleSetRevisions", "RevisionId", "RevisionId", "NO ACTION", "NO ACTION", "NONE")],
        _ => []
    };

    private static IReadOnlyList<ColumnShape> ColumnsFor(string table) => table switch
    {
        "GrammarCoverageSegmentations" => [C("Id", "TEXT", true, 1), C("Payload", "TEXT", true)],
        "GrammarCoverageMeasurements" => [C("StampId", "TEXT", true, 1), C("Payload", "TEXT", true)],
        "GrammarCoverageNoAnalysisRank" =>
            [C("StampId", "TEXT", true, 1), C("NegativeWeight", "INTEGER", true, 2), C("WordformId", "TEXT", true, 3),
                C("WritingSystemId", "TEXT", true), C("FormNfd", "TEXT", true)],
        "IndexedCorpusHeads" => [C("SourceId", "TEXT", true, 1), C("Generation", "TEXT", true),
            C("CheckedUtc", "TEXT", true), C("Freshness", "INTEGER", true)],
        "IndexedCorpusGenerations" => [C("Id", "TEXT", true, 1), C("SourceId", "TEXT", true),
            C("BindingJson", "TEXT", true), C("InventoryJson", "TEXT", true), C("DocumentDigest", "TEXT", true),
            C("DocumentCount", "INTEGER", true), C("TypeCount", "INTEGER", true), C("TokenCount", "INTEGER", true),
            C("Published", "INTEGER", true),
            C("PublishedUtc", "TEXT", true), C("ProjectionValid", "INTEGER", true)],
        "IndexedCorpusDocuments" => [C("Generation", "TEXT", true, 1), C("Ordinal", "INTEGER", true, 2),
            C("DocumentId", "TEXT", true), C("Container", "TEXT", true), C("Position", "INTEGER", true),
            C("RawHash", "TEXT", true), C("TextHash", "TEXT", true), C("Metadata", "TEXT"),
            C("ShardId", "INTEGER", true), C("Tokens", "INTEGER", true)],
        "IndexedCorpusShards" => [C("Id", "INTEGER", false, 1), C("StageGeneration", "TEXT", true), C("Digest", "TEXT", true)],
        "IndexedCorpusForms" => [C("Id", "INTEGER", false, 1), C("FormKey", "TEXT", true),
            C("WritingSystem", "TEXT", true), C("FormNfd", "TEXT")],
        "IndexedCorpusOccurrences" => [C("ShardId", "INTEGER", true, 1), C("Ordinal", "INTEGER", true, 2),
            C("FormId", "INTEGER", true), C("Segment", "INTEGER", true), C("Word", "INTEGER", true),
            C("ByteOffset", "INTEGER"), C("ByteLength", "INTEGER"), C("Verse", "TEXT"), C("Surface", "TEXT")],
        "IndexedCorpusWeights" => [C("Generation", "TEXT", true, 1), C("FormId", "INTEGER", true, 2),
            C("Frequency", "INTEGER", true)],
        "IndexedCorpusShardWeights" => [C("ShardId", "INTEGER", true, 1), C("FormId", "INTEGER", true, 2),
            C("Frequency", "INTEGER", true)],
        "SourceIndexState" => [C("SourceId", "TEXT", true, 1), C("Kind", "TEXT", true), C("Generation", "TEXT", true), C("SourceDigest", "TEXT", true), C("IdentityJson", "TEXT", true), C("Status", "TEXT", true), C("TokenizerVersion", "TEXT", true), C("AnchorVersion", "TEXT", true)],
        "SourcePassages" => [C("SourceId", "TEXT", true, 1), C("PassageId", "TEXT", true, 2), C("Locator", "TEXT", true), C("ContentHash", "TEXT", true), C("TotalPlaces", "INTEGER", true), C("EligiblePlaces", "INTEGER", true)],
        "SourceWordforms" => [C("SourceId", "TEXT", true, 1), C("WordformKey", "TEXT", true, 2), C("WritingSystem", "TEXT", true), C("Normalized", "TEXT", true), C("Display", "TEXT", true), C("FieldWorksId", "TEXT", false)],
        "SourceWordPlaces" => [C("SourceId", "TEXT", true, 1), C("PassageId", "TEXT", true, 2), C("Ordinal", "INTEGER", true, 3), C("Anchor", "TEXT", true), C("Verse", "TEXT", true), C("Surface", "TEXT", true), C("WordformKey", "TEXT", true), C("ReadingKey", "TEXT", false), C("Signature", "TEXT", false), C("State", "TEXT", true)],

        "query_snapshot" => [C("Id", "INTEGER", false, 1), C("TrialId", "TEXT", true),
            C("GrammarHash", "TEXT", true), C("BundleId", "TEXT", true), C("WritingSystem", "TEXT", true),
            C("GraphemesJson", "TEXT", true), C("UnresolvedVariants", "INTEGER", true), C("SourceWriteTicks", "INTEGER", true),
            C("TrialCreatedUtc", "TEXT", true), C("TrialQueueOrder", "REAL", true), C("CoverageJson", "TEXT", true)],
        "query_uses" => [C("Ordinal", "INTEGER", false, 1), C("TargetKind", "TEXT", true), C("RowJson", "TEXT", true)],
        "query_forms" or "query_stems" or "query_objects" => [C("Ordinal", "INTEGER", false, 1), C("RowJson", "TEXT", true)],
        "MotifMetadata" =>
        [C("Id", "INTEGER", false, 1), C("FullFwDataPath", "TEXT", true),
            C("FieldWorksProjectIdentity", "TEXT", true), C("MinimumWorkerVersion", "TEXT", true),
            C("CreatedUtc", "TEXT", true), C("CurrentAssessmentId", "TEXT"), C("SetupSkippedUtc", "TEXT")],
        // This default repeats the Contract constant; MotifDatabaseOpenTests pins both.
        "NamedSelections" =>
        [C("SelectionName", "TEXT", false, 1), C("TextIdsJson", "TEXT", true), C("AddedWordsJson", "TEXT", true),
            C("CreatedUtc", "TEXT", true), C("UpdatedUtc", "TEXT", true),
            C("TimeLimitMode", "TEXT", true), C("ExplicitPerWordLimitMs", "INTEGER"),
            C("PerWordParserWorkLimit", "INTEGER"), C("Revision", "INTEGER", true), C("AssessBudgetSeconds", "INTEGER", true, defaultValue: "3600"),
            C("WordListJson", "TEXT"), C("ExcludedTextIdsJson", "TEXT", true, defaultValue: "'[]'"),
            C("Kind", "TEXT", true, defaultValue: "'named'"), C("RegressionWordLimit", "INTEGER")],
        "CorpusWordOpinions" =>
        [C("FormKey", "TEXT", true, 1), C("Signature", "TEXT", true, 2), C("Agent", "TEXT", true, 3), C("ProposalId", "TEXT", true, 4),
            C("Form", "TEXT", true), C("Source", "TEXT", true), C("Decision", "TEXT", true), C("Rationale", "TEXT"),
            C("ReceiptId", "TEXT"), C("RecordedUtc", "TEXT", true), C("EndedUtc", "TEXT"), C("EndedKind", "TEXT")],
        "DefaultSelection" or "ParsimonySelection" => [C("Id", "INTEGER", false, 1), C("SelectionName", "TEXT", true)],
        "ParserRefusals" => [C("BaselineToken", "TEXT", false, 1), C("RefusalJson", "TEXT", true)],
        "GrammarChecks" =>
        [C("BaselineToken", "TEXT", true), C("ProposalId", "TEXT"), C("IntentDigest", "TEXT"),
            C("SelectionSha256", "TEXT", true), C("ParserStamp", "TEXT"), C("ResponseGzip", "BLOB", true),
            C("CheckedUtc", "TEXT", true)],
        "PendingChangeFits" =>
        [C("DraftRevision", "TEXT", true, 1), C("ProjectLastWriteUtcTicks", "INTEGER", true, 2),
            C("BaselineIdentity", "TEXT", true, 3), C("FitSummaryJson", "TEXT", true)],
        "ReviewMarks" =>
        [C("ProposalId", "TEXT", true, 1), C("EntryKey", "TEXT", true, 2), C("ContentDigest", "TEXT", true),
            C("EvidenceDigest", "TEXT", true), C("LookedAtUtc", "TEXT", true)],
        "ReadOccurrences" =>
        [C("TextId", "TEXT", true, 1), C("ParagraphId", "TEXT", true, 2),
            C("SegmentId", "TEXT", true, 3), C("WordIndex", "INTEGER", true, 4),
            C("FingerprintJson", "TEXT", true)],
        "Corpora" => [C("CorpusId", "TEXT", false, 1), C("ProvenanceJson", "TEXT", true),
            C("FileBacked", "INTEGER", true, defaultValue: "0")],
        "CorpusDocuments" =>
        [C("CorpusId", "TEXT", true, 1), C("DocumentId", "TEXT", true, 2), C("OrdinalIndex", "INTEGER", true),
            C("Title", "TEXT", true), C("Source", "TEXT", true), C("Text", "TEXT", true),
            C("ContentSha256", "TEXT", true), C("IngestedUtc", "TEXT", true), C("Licence", "TEXT"),
            C("CapabilitiesJson", "TEXT"), C("AttributesJson", "TEXT"), C("FileBacked", "INTEGER", true, defaultValue: "0")],
        "PhonologyAssessmentBindings" => [C("AssessmentId", "TEXT", true, 1), C("RevisionId", "TEXT", true),
            C("HeaderJson", "TEXT", true)],
        "PhonologyAssessmentRows" => [C("AssessmentId", "TEXT", true, 1), C("RevisionId", "TEXT", true),
            C("Ordinal", "INTEGER", true, 2), C("ExampleId", "TEXT", true), C("EvidenceJson", "TEXT", true),
            C("SummaryJson", "TEXT", true)],
        "PhonologyAssessmentDependencies" => [C("AssessmentId", "TEXT", true, 1), C("Ordinal", "INTEGER", true, 2),
            C("Path", "TEXT", true), C("Sha256", "TEXT", true)],
        "BeforeAssessmentBinding" => [C("Id", "INTEGER", false, 1), C("AssessmentId", "TEXT", true),
            C("SemanticIdentityJson", "TEXT", true)],
        "AssessmentInvocations" => [C("InvocationId", "TEXT", false, 1), C("EvidenceJson", "TEXT", true), C("InputProfileJson", "TEXT", false)],
        "Assessments" =>
        [C("AssessmentId", "TEXT", false, 1), C("SelectionName", "TEXT"), C("SelectionWordsJson", "TEXT"),
            C("SelectionSha256", "TEXT"), C("SelectionProvenanceJson", "TEXT"), C("OutcomeDigest", "TEXT"),
            C("SemanticDigest", "TEXT"), C("GrammarSourceSha256", "TEXT", true),
            C("ModelFingerprint", "TEXT"), C("Pipeline", "TEXT"), C("DiagnosticCount", "INTEGER"),
            C("SavedUtc", "TEXT", true), C("ProposalId", "TEXT"), C("ProposalIntentDigest", "TEXT"),
            C("Assessor", "TEXT", true), C("Kind", "TEXT", true), C("ScopeJson", "TEXT", true),
            C("ScopeDigest", "TEXT", true), C("TokeniserName", "TEXT"), C("TokeniserVersion", "TEXT"),
            C("BaselineToken", "TEXT", true), C("InvocationId", "TEXT"), C("ReplacesAssessmentId", "TEXT"), C("SubjectKind", "TEXT", true), C("SubjectJson", "TEXT"),
            C("BaseAssessmentId", "TEXT"), C("SelectionWordsPayload", "BLOB"), C("ScopePayload", "BLOB"), C("WorkDeltaPayload", "BLOB"),
            C("LayerId", "INTEGER")],
        "ResultLayers" => [C("LayerId", "INTEGER", false, 1), C("BaseLayerId", "INTEGER")],
        "Morphs" => [C("MorphId", "INTEGER", false, 1), C("MorphJson", "TEXT", true)],
        "Judgements" => [C("JudgementId", "INTEGER", false, 1), C("JudgementJson", "TEXT", true)],
        "WordResults" =>
        [C("LayerId", "INTEGER", true, 1), C("Word", "TEXT", true, 2), C("Ordinal", "INTEGER", true),
            C("Ending", "INTEGER", true), C("ElapsedMs", "INTEGER"), C("ParserWork", "INTEGER"), C("Readings", "BLOB"),
            C("JudgementId", "INTEGER", true), C("ExtraJson", "TEXT")],
        "AssessmentWordPayloads" => [C("Hash", "BLOB", true, 1), C("Payload", "BLOB", true)],
        "AssessmentWordSetBindings" => [C("AssessmentId", "TEXT", true, 1), C("OwnerAssessmentId", "TEXT", true)],
        "AssessedWords" =>
        [C("AssessedWordId", "INTEGER", false, 1), C("AssessmentId", "TEXT", true), C("OrdinalIndex", "INTEGER", true),
            C("Word", "TEXT", true), C("Outcome", "TEXT", true), C("ElapsedMs", "INTEGER"),
            C("RawSignature", "TEXT"),
            C("MorphologyJson", "BLOB"), C("CorrectnessJson", "BLOB"), C("ProjectStanding", "TEXT"),
            C("OccurrenceCount", "INTEGER"), C("ReadingGradesJson", "BLOB"), C("AnalysisComparisonJson", "BLOB"), C("MissedApprovedCount", "INTEGER"),
            C("MissedApprovedJson", "BLOB"), C("IsIncomplete", "INTEGER", true, defaultValue: "0"),
            C("Attempts", "INTEGER"), C("ParserWork", "INTEGER"), C("LowercaseOf", "TEXT")],
        "BaselineSummaries" => [C("ProjectKey", "TEXT", false, 1), C("SummaryJson", "TEXT", true)],
        "BaselineTextWords" => [C("ProjectKey", "TEXT", true, 1), C("TextId", "TEXT", true, 2),
            C("BundleDigest", "TEXT", true), C("TextJson", "TEXT", true)],
        "BaselineTextWordforms" => [C("ProjectKey", "TEXT", true, 1), C("WordformId", "TEXT", true, 2),
            C("BundleDigest", "TEXT", true), C("WordformJson", "TEXT", true)],
        "BaselineTextReadIndex" => [C("ProjectKey", "TEXT", true, 1), C("TextId", "TEXT", true, 2),
            C("BundleDigest", "TEXT", true), C("IndexJson", "TEXT", true)],
        "ProgressState" => [C("Id", "INTEGER", false, 1), C("Revision", "TEXT", true), C("ContentRevision", "TEXT", true),
            C("JudgementRevision", "TEXT", true), C("SourceLastWriteUtc", "TEXT", true), C("PendingReceiptId", "TEXT"),
            C("TotalsJson", "TEXT", true), C("ExcludedJson", "TEXT", true), C("SourceIdentityJson", "TEXT")],
        "ProgressTexts" => [C("TextId", "TEXT", false, 1), C("Title", "TEXT", true), C("CountsJson", "TEXT", true),
            C("IncidenceJson", "TEXT", true), C("ExcludedJson", "TEXT", true)],
        "ParsimonyBundles" => [C("BundleId", "TEXT", false, 1), C("BaselineTokenJson", "TEXT", true),
            C("ProjectKey", "TEXT", true), C("BaselineDigest", "TEXT", true), C("MaterialKey", "TEXT", true),
            C("EvidenceDirectory", "TEXT", true), C("GrammarFactsPath", "TEXT", true), C("EvidencePath", "TEXT", true),
            C("BaselineRootDirectory", "TEXT", true), C("InputKind", "TEXT", true), C("CandidateIdentity", "TEXT"),
            C("ModelFingerprint", "TEXT", true), C("GrammarFactsSchemaVersion", "INTEGER", true),
            C("GrammarFactsSha256", "TEXT", true), C("EvidenceSchemaVersion", "INTEGER", true),
            C("EvidenceSha256", "TEXT", true), C("CreatedUtc", "TEXT", true),
            C("State", "TEXT", true, defaultValue: "'available'"), C("UnavailableReason", "TEXT")],
        "ParsimonyFrozenViews" => [C("BundleId", "TEXT", true, 1), C("ViewCode", "TEXT", true, 2),
            C("FilterDigest", "TEXT", true, 3), C("ViewVersion", "INTEGER", true), C("ItemsDigest", "TEXT", true),
            C("RowCount", "INTEGER", true), C("ResultJson", "TEXT", true)],
        "ParsimonyBundleReferences" => [C("BundleId", "TEXT", true, 1), C("ReferenceKind", "TEXT", true, 2),
            C("ReferenceId", "TEXT", true, 3), C("CreatedUtc", "TEXT", true)],
        "ParsimonyReaderLeases" => [C("LeaseId", "TEXT", false, 1), C("BundleId", "TEXT", true),
            C("OwnerId", "TEXT", true), C("CreatedUtc", "TEXT", true), C("HeartbeatUtc", "TEXT", true),
            C("ExpiresUtc", "TEXT", true)],
        "ParsimonyBuildClaims" => [C("BundleId", "TEXT", false, 1), C("ProjectKey", "TEXT", true),
            C("JobId", "TEXT", true), C("ClaimToken", "TEXT", true), C("BaselineRootDirectory", "TEXT", true),
            C("WorkingDirectory", "TEXT", true), C("StagingDirectory", "TEXT"), C("FinalDirectory", "TEXT"),
            C("CreatedUtc", "TEXT", true)],
        "CurrentParsimonyBundles" => [C("ProjectKey", "TEXT", true, 1), C("InputKind", "TEXT", true, 2),
            C("BundleId", "TEXT", true)],
        "ReviewReports" =>
        [C("ReportId", "TEXT", false, 1), C("ProjectKey", "TEXT", true), C("ProposalId", "TEXT", true),
            C("TrialJobId", "TEXT", true), C("ManifestDigest", "TEXT", true), C("SummaryJson", "TEXT", true),
            C("SummaryDigest", "TEXT", true), C("InputReferencesJson", "TEXT", true),
            C("DetailAvailable", "INTEGER", true), C("DetailBytes", "INTEGER", true), C("CreatedUtc", "TEXT", true),
            C("IsDeltaIndexed", "INTEGER", true, defaultValue: "0"), C("ProvenanceJson", "TEXT")],
        "ReviewReportCases" =>
        [C("ReportId", "TEXT", true, 1), C("CaseKey", "TEXT", true, 2), C("WordKey", "TEXT", true),
            C("Word", "TEXT", true), C("WritingSystemId", "TEXT"), C("WordSort", "BLOB", true),
            C("WritingSystemSort", "BLOB", true), C("FactsJson", "TEXT", true)],
        "ReviewReportMemberships" =>
        [C("ReportId", "TEXT", true, 1), C("CaseKey", "TEXT", true, 2), C("Ordinal", "INTEGER", true, 3),
            C("SetId", "TEXT", true), C("Role", "TEXT", true), C("CellId", "TEXT"), C("VariantId", "TEXT"),
            C("FactsJson", "TEXT", true)],
        "ReviewReportEvents" =>
        [C("ReportId", "TEXT", true, 1), C("CaseKey", "TEXT", true, 2), C("Ordinal", "INTEGER", true, 3),
            C("FactsJson", "TEXT", true), C("PayloadHash", "BLOB")],
        "ProposalDifferences" =>
        [C("DifferenceId", "TEXT", false, 1), C("ProposalId", "TEXT", true), C("TrialJobId", "TEXT", true),
            C("BeforeAssessmentId", "TEXT", true), C("AfterAssessmentId", "TEXT", true), C("TextId", "TEXT", true),
            C("Reference", "TEXT", true), C("BaselineToken", "TEXT", true), C("SummaryJson", "TEXT", true), C("SummaryDigest", "TEXT", true),
            C("CreatedUtc", "TEXT", true), C("WordDetailDroppedUtc", "TEXT", false)],
        "ProposalDifferenceCases" =>
        [C("DifferenceId", "TEXT", true, 1), C("CaseKey", "TEXT", true, 2), C("Word", "TEXT", true),
            C("OccurrenceCount", "INTEGER", true), C("BeforeState", "TEXT", true), C("AfterState", "TEXT", true),
            C("CouldBeBad", "INTEGER", true), C("FactsJson", "TEXT", true), C("FactsDigest", "TEXT", true)],
        "ProposalDifferenceOccurrences" =>
        [C("DifferenceId", "TEXT", true, 1), C("TextId", "TEXT", true, 2), C("SegmentId", "TEXT", true, 3),
            C("OccurrenceIndex", "INTEGER", true, 4), C("LineNumber", "INTEGER", true), C("CaseKey", "TEXT", true)],
        "ProposalDifferenceBuckets" =>
        [C("DifferenceId", "TEXT", true, 1), C("CaseKey", "TEXT", true, 2), C("Bucket", "TEXT", true, 3)],
        "ParsedAnalyses" =>
        [C("AssessedWordId", "INTEGER", true), C("OrdinalIndex", "INTEGER", true), C("CategoryGuid", "TEXT"),
            C("MorphemeGuidsJson", "TEXT", true), C("RootIndex", "INTEGER", true), C("IdentityDigest", "TEXT", true)],
        "AssessmentPins" =>
        [C("AssessmentId", "TEXT", true, 1), C("PinnedBy", "TEXT", true, 2), C("PinnedUtc", "TEXT", true)],
        "Proposals" =>
        [C("ProposalId", "TEXT", false, 1), C("CurrentIntentDigest", "TEXT"), C("Status", "TEXT", true),
            C("Label", "TEXT"), C("Rationale", "TEXT"), C("RationaleIntentDigest", "TEXT"),
            C("RationaleUpdatedUtc", "TEXT"),
            C("SupersededBy", "TEXT"), C("AnchorJson", "TEXT"),
            C("ArchivedUtc", "TEXT"), C("DraftName", "TEXT"), C("DraftJson", "TEXT"), C("Role", "TEXT"), C("RequestId", "TEXT"), C("CreatedBy", "TEXT"),
            C("BlackJson", "TEXT")],
        "Requests" =>
        [C("RequestId", "TEXT", false, 1), C("TargetKind", "TEXT", true), C("TargetId", "TEXT", true),
            C("TargetLabel", "TEXT", true), C("Note", "TEXT"), C("Status", "TEXT", true, defaultValue: "'open'"),
            C("CreatedUtc", "TEXT", true), C("ClosedUtc", "TEXT"), C("AskedAgainOf", "TEXT")],
        "Hypotheses" =>
        [C("HypothesisId", "TEXT", false, 1), C("Seq", "INTEGER", true), C("Pattern", "TEXT"),
            C("Statement", "TEXT", true), C("Mechanism", "TEXT", true), C("ChangeText", "TEXT", true),
            C("Environment", "TEXT", true, defaultValue: "''"), C("HostClass", "TEXT", true, defaultValue: "''"),
            C("Slot", "TEXT", true, defaultValue: "''"), C("Neighbour", "TEXT"),
            C("PredictionsJson", "TEXT", true, defaultValue: "'[]'"), C("Falsifier", "TEXT"), C("Exceptions", "TEXT"),
            C("ObjectsAdded", "INTEGER"), C("AttestedTypesGained", "INTEGER"),
            C("QuestionsJson", "TEXT", true, defaultValue: "'[]'"),
            C("Status", "TEXT", true, defaultValue: "'proposed'"), C("Decision", "TEXT"), C("SupersededBy", "TEXT"),
            C("GdrId", "TEXT"), C("GdrSection", "TEXT"), C("GdrNone", "TEXT"),
            C("SealedVerdict", "TEXT"), C("VerdictSource", "TEXT"), C("WordQuestionsAsked", "INTEGER"),
            C("ObjectsBefore", "INTEGER"), C("TypesBefore", "INTEGER"), C("ObjectsAfter", "INTEGER"),
            C("TypesAfter", "INTEGER"), C("AgentHours", "REAL"), C("AlternativeHours", "REAL"),
            C("CreatedUtc", "TEXT", true), C("UpdatedUtc", "TEXT", true)],
        "WordTypeDispositions" =>
        [C("DispositionId", "INTEGER", false, 1), C("FormKey", "TEXT", true), C("Form", "TEXT", true),
            C("Category", "TEXT", true), C("Evidence", "TEXT", true), C("Intended", "TEXT"),
            C("RecordedBy", "TEXT", true), C("RecordedUtc", "TEXT", true), C("EndedUtc", "TEXT"),
            C("EndedKind", "TEXT"), C("EndedBy", "TEXT"), C("EndedNote", "TEXT")],
        "CorpusScreenSummaries" =>
        [C("SummaryId", "INTEGER", false, 1), C("GrammarKind", "TEXT", true), C("GrammarDigest", "TEXT", true),
            C("CorpusDigest", "TEXT", true), C("Backend", "TEXT", true), C("ParserIdentity", "TEXT", true),
            C("BaselineDigest", "TEXT"), C("TakenUtc", "TEXT", true), C("SummaryJson", "TEXT", true)],
        "BacklogItems" =>
        [C("ItemId", "TEXT", false, 1), C("Seq", "INTEGER", true), C("Title", "TEXT", true), C("Intent", "TEXT"),
            C("Scope", "TEXT"), C("WordSet", "TEXT"), C("WordsJson", "TEXT", true, defaultValue: "'[]'"), C("Effect", "TEXT"),
            C("Rung", "INTEGER"), C("RungTriedJson", "TEXT", true, defaultValue: "'[]'"),
            C("CitesJson", "TEXT", true, defaultValue: "'[]'"), C("IsQuestion", "INTEGER", true, defaultValue: "0"),
            C("ParentId", "TEXT"), C("Position", "INTEGER", true), C("CreatedBy", "TEXT", true), C("CreatedSession", "TEXT"),
            C("CreatedUtc", "TEXT", true), C("UpdatedBy", "TEXT", true), C("UpdatedUtc", "TEXT", true),
            C("ClosedKind", "TEXT"), C("ClosedText", "TEXT"), C("ClosedGuide", "TEXT"), C("ClosedRefKind", "TEXT"),
            C("ClosedRef", "TEXT"), C("ClosedBy", "TEXT"), C("ClosedUtc", "TEXT")],
        "BacklogLabels" => [C("Name", "TEXT", false, 1), C("Description", "TEXT", true, defaultValue: "''")],
        "BacklogOwnerLabels" => [C("OwnerId", "TEXT", true, 1), C("Label", "TEXT", true, 2)],
        "BacklogLinks" =>
        [C("LinkId", "INTEGER", false, 1), C("OwnerId", "TEXT", true), C("Kind", "TEXT", true), C("Ref", "TEXT", true),
            C("Text", "TEXT"), C("CreatedBy", "TEXT", true), C("CreatedUtc", "TEXT", true), C("ClearedUtc", "TEXT"),
            C("Answer", "TEXT")],
        "MotifStoreIdentity" => [C("Id", "INTEGER", false, 1), C("StoreId", "TEXT", true)],
        "StoreRelocations" =>
        [C("RelocationId", "INTEGER", false, 1), C("OldFwDataPath", "TEXT", true), C("NewFwDataPath", "TEXT", true),
            C("RelocatedUtc", "TEXT", true), C("Basis", "TEXT", true)],
        "HypothesisProposals" =>
        [C("HypothesisId", "TEXT", true, 1), C("ProposalId", "TEXT", true, 2), C("LinkedUtc", "TEXT", true)],
        "HypothesisTests" =>
        [C("HypothesisId", "TEXT", true, 1), C("TestNumber", "INTEGER", true, 2), C("Verdict", "TEXT", true),
            C("PredictedForms", "INTEGER", true), C("RuleHits", "INTEGER", true), C("ControlHitsJson", "TEXT", true),
            C("Margin", "INTEGER", true), C("TrialAttestedLosses", "INTEGER"), C("TrialNewReadings", "INTEGER"),
            C("TrialWorkSteps", "INTEGER"), C("Command", "TEXT"), C("RecordedUtc", "TEXT", true)],
        "ProposalRevisions" =>
        [C("ProposalId", "TEXT", true, 1), C("IntentDigest", "TEXT", true, 2),
            C("ProposalJson", "BLOB", true), C("CreatedUtc", "TEXT", true)],
        "ProposalRationaleRevisions" =>
        [C("RevisionId", "INTEGER", false, 1), C("ProposalId", "TEXT", true), C("Text", "TEXT", true),
            C("IntentDigest", "TEXT"), C("AuthorLabel", "TEXT"), C("PersonName", "TEXT", true), C("CreatedUtc", "TEXT", true)],
        "ProposalComments" =>
        [C("CommentId", "INTEGER", false, 1), C("ProposalId", "TEXT", true), C("Kind", "TEXT", true, defaultValue: "'standard'"),
            C("AuthorLabel", "TEXT"), C("PersonName", "TEXT", true), C("Text", "TEXT", true), C("IntentDigest", "TEXT"),
            C("CreatedUtc", "TEXT", true), C("EditedUtc", "TEXT")],
        "ProposalPictures" =>
        [C("PictureId", "INTEGER", false, 1), C("ProposalId", "TEXT", true), C("CommentId", "INTEGER"),
            C("MediaType", "TEXT", true), C("Width", "INTEGER", true), C("Height", "INTEGER", true),
            C("Bytes", "BLOB", true), C("CreatedUtc", "TEXT", true), C("Caption", "TEXT")],
        "Receipts" =>
        [C("ReceiptId", "TEXT", false, 1), C("ProposalId", "TEXT", true),
            C("IntentDigest", "TEXT", true), C("ReceiptJson", "TEXT", true), C("RecordedUtc", "TEXT", true)],
        "Reports" =>
        [C("ReportId", "TEXT", false, 1), C("ProposalId", "TEXT"), C("AssessmentId", "TEXT"),
            C("ReportJson", "TEXT", true), C("EvidenceJson", "TEXT"), C("CreatedUtc", "TEXT", true),
            C("Kind", "TEXT"), C("RenderedText", "TEXT")],
        "Jobs" =>
        [C("JobId", "TEXT", false, 1), C("ProjectKey", "TEXT", true), C("Kind", "TEXT", true), C("Status", "TEXT", true),
            C("Attempt", "INTEGER", true, defaultValue: "1"), C("LineageId", "TEXT", true),
            C("ResultJson", "TEXT"), C("ProgressJson", "TEXT"), C("CancellationRequested", "INTEGER", true, defaultValue: "0"),
            C("CreatedUtc", "TEXT", true), C("UpdatedUtc", "TEXT", true), C("Version", "INTEGER", true, defaultValue: "0"),
            C("DryRunPublished", "INTEGER", true, defaultValue: "0"),
            C("FailureCategory", "TEXT", true, defaultValue: "'none'"), C("NotBeforeUtc", "TEXT"), C("ArchivedUtc", "TEXT"),
            C("OwnerId", "TEXT"), C("ClaimToken", "TEXT"), C("LeaseUntilUtc", "TEXT"), C("HeartbeatUtc", "TEXT"),
            C("QueueOrder", "REAL", true, defaultValue: "CAST((julianday('now') - 2440587.5) * 86400000.0 AS REAL)"),
            C("TrialProposalId", "TEXT"), C("TrialSample", "TEXT")],
        "JobPayloads" =>
        [C("JobId", "TEXT", false, 1), C("InputJson", "TEXT", true), C("DryRunJson", "TEXT")],
        "Baselines" =>
        [C("ProjectKey", "TEXT", false, 1), C("ProjectIdentity", "TEXT", true),
            C("SemanticSnapshotDigest", "TEXT", true), C("ProjectionVersion", "TEXT", true),
            C("CapturedUtc", "TEXT", true), C("BundleDigest", "TEXT", true),
            C("CapturedHostSessionId", "TEXT"), C("CapturedEditGeneration", "INTEGER"),
            C("RootDirectory", "TEXT", true), C("FwDataPath", "TEXT", true), C("PublishedUtc", "TEXT", true),
            C("SourceLastWriteUtc", "TEXT", true)],
        "RetainedInvocations" =>
        [C("InvocationId", "TEXT", false, 1), C("ProjectKey", "TEXT", true),
            C("BaselineToken", "TEXT", true), C("BaselineRootDirectory", "TEXT", true),
            C("BaselineFwDataPath", "TEXT", true), C("BaselineSourceLastWriteUtc", "TEXT", true),
            C("BaselinePublishedUtc", "TEXT", true), C("SavedUtc", "TEXT", true),
            C("SelectionDescriptorJson", "TEXT", true), C("SelectionDescriptorSha256", "TEXT", true),
            C("ExpectedKindsJson", "TEXT", true),
            C("Assessor", "TEXT", true),
            C("ScopeJson", "TEXT", true), C("ScopeDigest", "TEXT", true),
            C("ArtifactInvocationId", "TEXT", true),
            C("SelectionDescriptorPayload", "BLOB"), C("ScopePayload", "BLOB")],
        "RetainedInvocationMembers" =>
        [C("InvocationId", "TEXT", true, 1), C("Kind", "TEXT", true, 2),
            C("AssessmentId", "TEXT", true)],
        "PhonologyExampleSets" =>
        [C("SetId", "TEXT", false, 1), C("Name", "TEXT", true), C("CurrentRevisionId", "TEXT", true)],
        "PhonologyExampleSetRevisions" =>
        [C("RevisionId", "TEXT", false, 1), C("SetId", "TEXT", true), C("RevisionNumber", "INTEGER", true),
            C("ExecutableSha256", "TEXT", true), C("CitedRevisionSha256", "TEXT", true),
            C("ExampleCount", "INTEGER", true), C("ProposalId", "TEXT"), C("SavedUtc", "TEXT", true)],
        "PhonologyExamples" =>
        [C("RevisionId", "TEXT", true, 1), C("Ordinal", "INTEGER", true, 2), C("ExampleId", "TEXT", true),
            C("Underlying", "TEXT", true), C("ExpectedJson", "TEXT", true), C("ContextJson", "TEXT", true),
            C("CitationJson", "TEXT")],
        _ => throw new InvalidDataException($"Motif table {table} is not registered.")
    };

    private static ColumnShape C(string name, string type, bool notNull = false, int primaryKey = 0,
        string? defaultValue = null) => new(name, type, notNull, defaultValue, primaryKey);

    private sealed record ColumnShape(
        string Name,
        string Type,
        bool NotNull,
        string? DefaultValue,
        int PrimaryKey)
    {
        public bool Matches(ColumnShape expected) =>
            StringComparer.OrdinalIgnoreCase.Equals(Name, expected.Name) &&
            StringComparer.OrdinalIgnoreCase.Equals(Type, expected.Type) &&
            NotNull == expected.NotNull &&
            DefaultValue == expected.DefaultValue &&
            PrimaryKey == expected.PrimaryKey;
    }

    private sealed record ForeignKeyShape(
        string Table,
        string From,
        string To,
        string OnUpdate,
        string OnDelete,
        string Match);

    private const string IndexedCorpusDdl = """
        CREATE TABLE IndexedCorpusGenerations (
            Id TEXT NOT NULL PRIMARY KEY,
            SourceId TEXT NOT NULL,
            BindingJson TEXT NOT NULL,
            InventoryJson TEXT NOT NULL,
            DocumentDigest TEXT NOT NULL,
            DocumentCount INTEGER NOT NULL,
            TypeCount INTEGER NOT NULL,
            TokenCount INTEGER NOT NULL,
            Published INTEGER NOT NULL CHECK (Published IN (0, 1)),
            PublishedUtc TEXT NOT NULL,
            ProjectionValid INTEGER NOT NULL CHECK (ProjectionValid IN (0, 1))
        );
        CREATE TABLE IndexedCorpusHeads (
            SourceId TEXT NOT NULL PRIMARY KEY,
            Generation TEXT NOT NULL REFERENCES IndexedCorpusGenerations(Id),
            CheckedUtc TEXT NOT NULL,
            Freshness INTEGER NOT NULL
        );
        CREATE TABLE IndexedCorpusShards (
            Id INTEGER PRIMARY KEY,
            StageGeneration TEXT NOT NULL REFERENCES IndexedCorpusGenerations(Id),
            Digest TEXT NOT NULL
        );
        CREATE INDEX IX_IndexedCorpusShards_Stage ON IndexedCorpusShards (StageGeneration);
        CREATE TABLE IndexedCorpusDocuments (
            Generation TEXT NOT NULL REFERENCES IndexedCorpusGenerations(Id) ON DELETE CASCADE,
            Ordinal INTEGER NOT NULL,
            DocumentId TEXT NOT NULL,
            Container TEXT NOT NULL,
            Position INTEGER NOT NULL,
            RawHash TEXT NOT NULL,
            TextHash TEXT NOT NULL,
            Metadata TEXT,
            ShardId INTEGER NOT NULL REFERENCES IndexedCorpusShards(Id),
            Tokens INTEGER NOT NULL,
            PRIMARY KEY (Generation, Ordinal),
            UNIQUE (Generation, DocumentId)
        ) WITHOUT ROWID;
        CREATE INDEX IX_IndexedCorpusDocuments_Shard ON IndexedCorpusDocuments (ShardId);
        CREATE TABLE IndexedCorpusForms (
            Id INTEGER PRIMARY KEY,
            FormKey TEXT NOT NULL UNIQUE,
            WritingSystem TEXT NOT NULL,
            FormNfd TEXT
        );
        CREATE TABLE IndexedCorpusOccurrences (
            ShardId INTEGER NOT NULL REFERENCES IndexedCorpusShards(Id) ON DELETE CASCADE,
            Ordinal INTEGER NOT NULL,
            FormId INTEGER NOT NULL REFERENCES IndexedCorpusForms(Id),
            Segment INTEGER NOT NULL,
            Word INTEGER NOT NULL,
            ByteOffset INTEGER CHECK (ByteOffset > 0),
            ByteLength INTEGER CHECK (ByteLength > 0),
            Verse TEXT,
            Surface TEXT,
            PRIMARY KEY (ShardId, Ordinal)
        ) WITHOUT ROWID;
        CREATE INDEX IX_IndexedCorpusOccurrences_Form ON IndexedCorpusOccurrences (FormId, ShardId, Ordinal);
        CREATE UNIQUE INDEX IX_IndexedCorpusOccurrences_Anchor ON IndexedCorpusOccurrences (ShardId, Segment, Word);
        CREATE TABLE IndexedCorpusShardWeights (
            ShardId INTEGER NOT NULL REFERENCES IndexedCorpusShards(Id) ON DELETE CASCADE,
            FormId INTEGER NOT NULL REFERENCES IndexedCorpusForms(Id),
            Frequency INTEGER NOT NULL CHECK (Frequency > 0),
            PRIMARY KEY (ShardId, FormId)
        ) WITHOUT ROWID;
        CREATE TABLE IndexedCorpusWeights (
            Generation TEXT NOT NULL REFERENCES IndexedCorpusGenerations(Id) ON DELETE CASCADE,
            FormId INTEGER NOT NULL REFERENCES IndexedCorpusForms(Id),
            Frequency INTEGER NOT NULL CHECK (Frequency > 0),
            PRIMARY KEY (Generation, FormId)
        ) WITHOUT ROWID;
        """;

    internal const string SourceIndexDdl = """
        CREATE TABLE SourceIndexState (
            SourceId TEXT COLLATE NOCASE NOT NULL,
            Kind TEXT NOT NULL,
            Generation TEXT NOT NULL,
            SourceDigest TEXT NOT NULL,
            IdentityJson TEXT NOT NULL,
            Status TEXT NOT NULL,
            TokenizerVersion TEXT NOT NULL,
            AnchorVersion TEXT NOT NULL,
            PRIMARY KEY (SourceId)
        );
        CREATE TABLE SourcePassages (
            SourceId TEXT COLLATE NOCASE NOT NULL,
            PassageId TEXT NOT NULL,
            Locator TEXT NOT NULL,
            ContentHash TEXT NOT NULL,
            TotalPlaces INTEGER NOT NULL,
            EligiblePlaces INTEGER NOT NULL,
            PRIMARY KEY (SourceId, PassageId),
            CHECK (TotalPlaces >= 0 AND EligiblePlaces BETWEEN 0 AND TotalPlaces)
        );
        CREATE TABLE SourceWordforms (
            SourceId TEXT COLLATE NOCASE NOT NULL,
            WordformKey TEXT NOT NULL,
            WritingSystem TEXT NOT NULL,
            Normalized TEXT NOT NULL,
            Display TEXT NOT NULL,
            FieldWorksId TEXT,
            PRIMARY KEY (SourceId, WordformKey)
        );
        CREATE TABLE SourceWordPlaces (
            SourceId TEXT COLLATE NOCASE NOT NULL,
            PassageId TEXT NOT NULL,
            Ordinal INTEGER NOT NULL,
            Anchor TEXT NOT NULL,
            Verse TEXT NOT NULL,
            Surface TEXT NOT NULL,
            WordformKey TEXT NOT NULL,
            ReadingKey TEXT,
            Signature TEXT,
            State TEXT NOT NULL,
            PRIMARY KEY (SourceId, PassageId, Ordinal),
            CHECK (Ordinal >= 0),
            UNIQUE (SourceId, PassageId, Anchor),
            FOREIGN KEY (SourceId, PassageId) REFERENCES SourcePassages (SourceId, PassageId),
            FOREIGN KEY (SourceId, WordformKey) REFERENCES SourceWordforms (SourceId, WordformKey)
        );
        """;

    private const string ParserRefusalDdl = """
        CREATE TABLE ParserRefusals (
            BaselineToken TEXT PRIMARY KEY,
            RefusalJson TEXT NOT NULL
        );
        """;

    private const string GrammarCoverageDdl = """
        CREATE TABLE GrammarCoverageSegmentations (Id TEXT PRIMARY KEY, Payload TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE GrammarCoverageMeasurements (StampId TEXT PRIMARY KEY, Payload TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE GrammarCoverageNoAnalysisRank (
            StampId TEXT NOT NULL REFERENCES GrammarCoverageMeasurements(StampId) ON DELETE CASCADE,
            NegativeWeight INTEGER NOT NULL, WordformId TEXT NOT NULL,
            WritingSystemId TEXT NOT NULL, FormNfd TEXT NOT NULL,
            PRIMARY KEY (StampId, NegativeWeight, WordformId)
        ) WITHOUT ROWID;

        """;

    private const string MetadataDdl = """
        CREATE TABLE MotifMetadata (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            FullFwDataPath TEXT NOT NULL,
            FieldWorksProjectIdentity TEXT NOT NULL,
            MinimumWorkerVersion TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            CurrentAssessmentId TEXT NULL,
            SetupSkippedUtc TEXT NULL
        );

        """;

    /// <summary>The table <c>store relocate</c> appends to; it is also created on demand in an older-schema store.</summary>
    internal const string StoreRelocationDdl = """
        CREATE TABLE IF NOT EXISTS StoreRelocations (
            RelocationId INTEGER PRIMARY KEY AUTOINCREMENT,
            OldFwDataPath TEXT NOT NULL,
            NewFwDataPath TEXT NOT NULL,
            RelocatedUtc TEXT NOT NULL,
            Basis TEXT NOT NULL CHECK (Basis IN ('project-guid', 'name'))
        );

        """;

    /// <summary>
    /// A word type's disposition. A row stands until <c>EndedUtc</c> is set, and an ended row is history, so one
    /// type has at most one standing row and any number of ended ones.
    /// </summary>
    internal const string WordTypeDispositionDdl = """
        CREATE TABLE WordTypeDispositions (
            DispositionId INTEGER PRIMARY KEY AUTOINCREMENT,
            FormKey TEXT NOT NULL,
            Form TEXT NOT NULL,
            Category TEXT NOT NULL CHECK (Category IN
                ('name', 'loan', 'other-language', 'abbreviation', 'numeral', 'non-word', 'misspelling')),
            Evidence TEXT NOT NULL CHECK (length(trim(Evidence)) > 0),
            Intended TEXT NULL,
            RecordedBy TEXT NOT NULL,
            RecordedUtc TEXT NOT NULL,
            EndedUtc TEXT NULL,
            EndedKind TEXT NULL CHECK (EndedKind IS NULL OR EndedKind IN ('replaced', 'cleared')),
            EndedBy TEXT NULL,
            EndedNote TEXT NULL,
            CHECK ((Category = 'misspelling') = (Intended IS NOT NULL)),
            CHECK ((EndedUtc IS NULL) = (EndedKind IS NULL))
        );
        CREATE UNIQUE INDEX IX_WordTypeDispositions_Current ON WordTypeDispositions(FormKey) WHERE EndedUtc IS NULL;
        CREATE INDEX IX_WordTypeDispositions_History ON WordTypeDispositions(FormKey, DispositionId);
        CREATE INDEX IX_WordTypeDispositions_Category ON WordTypeDispositions(Category, FormKey) WHERE EndedUtc IS NULL;
        """;

    // Backlog items are workflow data of one grammar's store (ADR 0047); they never enter the FieldWorks project.
    internal const string BacklogDdl = """
        CREATE TABLE BacklogItems (
            ItemId TEXT PRIMARY KEY,
            Seq INTEGER NOT NULL,
            Title TEXT NOT NULL,
            Intent TEXT NULL,
            Scope TEXT NULL,
            WordSet TEXT NULL,
            WordsJson TEXT NOT NULL DEFAULT '[]',
            Effect TEXT NULL,
            Rung INTEGER NULL,
            RungTriedJson TEXT NOT NULL DEFAULT '[]',
            CitesJson TEXT NOT NULL DEFAULT '[]',
            IsQuestion INTEGER NOT NULL DEFAULT 0 CHECK (IsQuestion IN (0, 1)),
            ParentId TEXT NULL,
            Position INTEGER NOT NULL,
            CreatedBy TEXT NOT NULL,
            CreatedSession TEXT NULL,
            CreatedUtc TEXT NOT NULL,
            UpdatedBy TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL,
            ClosedKind TEXT NULL CHECK (ClosedKind IS NULL OR ClosedKind IN ('done', 'answered', 'dropped')),
            ClosedText TEXT NULL,
            ClosedGuide TEXT NULL,
            ClosedRefKind TEXT NULL,
            ClosedRef TEXT NULL,
            ClosedBy TEXT NULL,
            ClosedUtc TEXT NULL
        );
        CREATE INDEX IX_BacklogItems_Seq ON BacklogItems(Seq);
        CREATE INDEX IX_BacklogItems_Parent ON BacklogItems(ParentId, Position);
        CREATE TABLE BacklogLabels (
            Name TEXT PRIMARY KEY,
            Description TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE BacklogOwnerLabels (
            OwnerId TEXT NOT NULL,
            Label TEXT NOT NULL,
            PRIMARY KEY (OwnerId, Label)
        );
        CREATE INDEX IX_BacklogOwnerLabels_Label ON BacklogOwnerLabels(Label);
        CREATE TABLE BacklogLinks (
            LinkId INTEGER PRIMARY KEY AUTOINCREMENT,
            OwnerId TEXT NOT NULL,
            Kind TEXT NOT NULL,
            Ref TEXT NOT NULL,
            Text TEXT NULL,
            CreatedBy TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            ClearedUtc TEXT NULL,
            Answer TEXT NULL
        );
        CREATE INDEX IX_BacklogLinks_Owner ON BacklogLinks(OwnerId, Kind);
        CREATE INDEX IX_BacklogLinks_Ref ON BacklogLinks(Kind, Ref);
        """;

    /// <summary>
    /// One screen of a project's corpus: how many word types and tokens a grammar may parse, cannot parse or leaves unknown. A
    /// screen of the same grammar, corpus, backend and parser build replaces the last, so the table holds one row per measurement and
    /// its history over Baselines stays queryable by <c>TakenUtc</c> and <c>BaselineDigest</c>.
    /// </summary>
    internal const string CorpusScreenSummaryDdl = """
        CREATE TABLE CorpusScreenSummaries (
            SummaryId INTEGER PRIMARY KEY AUTOINCREMENT,
            GrammarKind TEXT NOT NULL,
            GrammarDigest TEXT NOT NULL,
            CorpusDigest TEXT NOT NULL,
            Backend TEXT NOT NULL,
            ParserIdentity TEXT NOT NULL,
            BaselineDigest TEXT NULL,
            TakenUtc TEXT NOT NULL,
            SummaryJson TEXT NOT NULL CHECK (length(SummaryJson) > 0)
        );
        CREATE UNIQUE INDEX IX_CorpusScreenSummaries_Key ON CorpusScreenSummaries(GrammarKind, GrammarDigest, CorpusDigest, Backend, ParserIdentity);
        CREATE INDEX IX_CorpusScreenSummaries_Taken ON CorpusScreenSummaries(TakenUtc);
        """;

    private const string CorpusDdl = """
        CREATE TABLE IF NOT EXISTS Corpora (
            CorpusId TEXT PRIMARY KEY,
            ProvenanceJson TEXT NOT NULL,
            FileBacked INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS CorpusDocuments (
            CorpusId TEXT NOT NULL REFERENCES Corpora(CorpusId),
            DocumentId TEXT NOT NULL,
            OrdinalIndex INTEGER NOT NULL,
            Title TEXT NOT NULL,
            Source TEXT NOT NULL,
            Text TEXT NOT NULL,
            ContentSha256 TEXT NOT NULL,
            IngestedUtc TEXT NOT NULL,
            Licence TEXT NULL,
            CapabilitiesJson TEXT NULL,
            AttributesJson TEXT NULL,
            FileBacked INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (CorpusId, DocumentId)
        );

        """;

    private const string ProposalWorkflowDdl = """
        CREATE TABLE Proposals (
            ProposalId TEXT PRIMARY KEY,
            CurrentIntentDigest TEXT NULL,
            Status TEXT NOT NULL,
            Label TEXT NULL,
            Rationale TEXT NULL,
            RationaleIntentDigest TEXT NULL,
            RationaleUpdatedUtc TEXT NULL,
            SupersededBy TEXT NULL,
            AnchorJson TEXT NULL,
            ArchivedUtc TEXT NULL,
            DraftName TEXT NULL,
            DraftJson TEXT NULL,
            Role TEXT NULL CHECK (Role IS NULL OR Role = 'pending-changes'),
            RequestId TEXT NULL,
            CreatedBy TEXT NULL,
            BlackJson TEXT NULL
        );
        CREATE UNIQUE INDEX IX_Proposals_DraftName ON Proposals(DraftName);
        CREATE UNIQUE INDEX IX_Proposals_OpenRole ON Proposals(Role) WHERE DraftName IS NOT NULL;

        CREATE TABLE ProposalRevisions (
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            IntentDigest TEXT NOT NULL,
            ProposalJson BLOB NOT NULL,
            CreatedUtc TEXT NOT NULL,
            PRIMARY KEY (ProposalId, IntentDigest)
        );

        CREATE TABLE ProposalRationaleRevisions (
            RevisionId INTEGER PRIMARY KEY AUTOINCREMENT,
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            Text TEXT NOT NULL,
            IntentDigest TEXT NULL,
            AuthorLabel TEXT NULL,
            PersonName TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL
        );
        CREATE INDEX IX_ProposalRationaleRevisions_Proposal ON ProposalRationaleRevisions(ProposalId, RevisionId);

        CREATE TABLE ProposalComments (
            CommentId INTEGER PRIMARY KEY AUTOINCREMENT,
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            Kind TEXT NOT NULL DEFAULT 'standard' CHECK (Kind IN ('standard', 'system')),
            AuthorLabel TEXT NULL,
            PersonName TEXT NOT NULL,
            Text TEXT NOT NULL,
            IntentDigest TEXT NULL,
            CreatedUtc TEXT NOT NULL,
            EditedUtc TEXT NULL
        );
        CREATE INDEX IX_ProposalComments_Proposal ON ProposalComments(ProposalId, CommentId);

        CREATE TABLE ProposalPictures (
            PictureId INTEGER PRIMARY KEY AUTOINCREMENT,
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            CommentId INTEGER NULL REFERENCES ProposalComments(CommentId),
            MediaType TEXT NOT NULL,
            Width INTEGER NOT NULL CHECK (Width > 0),
            Height INTEGER NOT NULL CHECK (Height > 0),
            Bytes BLOB NOT NULL,
            CreatedUtc TEXT NOT NULL,
            Caption TEXT NULL
        );
        CREATE INDEX IX_ProposalPictures_Proposal ON ProposalPictures(ProposalId, PictureId);

        CREATE TABLE Receipts (
            ReceiptId TEXT PRIMARY KEY,
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            IntentDigest TEXT NOT NULL,
            ReceiptJson TEXT NOT NULL,
            RecordedUtc TEXT NOT NULL
        );

        """;

    // This default repeats the Contract constant; MotifDatabaseOpenTests pins both.
    private const string SelectionDdl = """
        CREATE TABLE NamedSelections (
            SelectionName TEXT PRIMARY KEY,
            TextIdsJson TEXT NOT NULL,
            AddedWordsJson TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL,
            TimeLimitMode TEXT NOT NULL CHECK (TimeLimitMode IN ('Estimated', 'Explicit')),
            ExplicitPerWordLimitMs INTEGER NULL CHECK (ExplicitPerWordLimitMs IS NULL OR ExplicitPerWordLimitMs > 0),
            PerWordParserWorkLimit INTEGER NULL CHECK (PerWordParserWorkLimit IS NULL OR PerWordParserWorkLimit > 0),
            Revision INTEGER NOT NULL CHECK (Revision > 0),
            AssessBudgetSeconds INTEGER NOT NULL DEFAULT 3600 CHECK (AssessBudgetSeconds >= 60),
            WordListJson TEXT NULL,
            ExcludedTextIdsJson TEXT NOT NULL DEFAULT '[]',
            Kind TEXT NOT NULL DEFAULT 'named' CHECK (Kind IN ('named', 'regression')),
            RegressionWordLimit INTEGER NULL CHECK (RegressionWordLimit IS NULL OR RegressionWordLimit > 0),
            CHECK ((Kind = 'regression') = (SelectionName = 'regression')),
            CHECK (Kind = 'regression' OR RegressionWordLimit IS NULL)
        );

        CREATE TABLE CorpusWordOpinions (
            FormKey TEXT NOT NULL CHECK (length(FormKey) > 0),
            Signature TEXT NOT NULL CHECK (length(Signature) > 0),
            Agent TEXT NOT NULL CHECK (Agent IN ('person', 'Motif assistant')),
            ProposalId TEXT NOT NULL,
            Form TEXT NOT NULL,
            Source TEXT NOT NULL CHECK (Source IN ('answer')),
            Decision TEXT NOT NULL CHECK (Decision IN ('approve', 'disapprove')),
            Rationale TEXT NULL,
            ReceiptId TEXT NULL,
            RecordedUtc TEXT NOT NULL,
            EndedUtc TEXT NULL,
            EndedKind TEXT NULL CHECK (EndedKind IN ('superseded', 'overturned')),
            CHECK ((EndedUtc IS NULL) = (EndedKind IS NULL)),
            PRIMARY KEY (FormKey, Signature, Agent, ProposalId)
        );

        CREATE TABLE DefaultSelection (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            SelectionName TEXT NOT NULL REFERENCES NamedSelections(SelectionName)
        );

        CREATE TABLE ParsimonySelection (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            SelectionName TEXT NOT NULL REFERENCES NamedSelections(SelectionName)
        );

        """;

    private const string AssessmentDdl = """
        CREATE TABLE AssessmentInvocations (
            InvocationId TEXT PRIMARY KEY,
            EvidenceJson TEXT NOT NULL,
            InputProfileJson TEXT NULL
        );
        CREATE TABLE Assessments (
            AssessmentId TEXT PRIMARY KEY,
            SelectionName TEXT NULL,
            SelectionWordsJson TEXT NULL,
            SelectionSha256 TEXT NULL,
            SelectionProvenanceJson TEXT NULL,
            OutcomeDigest TEXT NULL,
            SemanticDigest TEXT NULL,
            GrammarSourceSha256 TEXT NOT NULL,
            ModelFingerprint TEXT NULL,
            Pipeline TEXT NULL,
            DiagnosticCount INTEGER NULL,
            SavedUtc TEXT NOT NULL,
            ProposalId TEXT NULL REFERENCES Proposals(ProposalId),
            ProposalIntentDigest TEXT NULL,
            Assessor TEXT NOT NULL,
            Kind TEXT NOT NULL,
            ScopeJson TEXT NOT NULL,
            ScopeDigest TEXT NOT NULL,
            TokeniserName TEXT NULL,
            TokeniserVersion TEXT NULL,
            BaselineToken TEXT NOT NULL,
            InvocationId TEXT NULL REFERENCES AssessmentInvocations(InvocationId),
            ReplacesAssessmentId TEXT NULL REFERENCES Assessments(AssessmentId),
            SubjectKind TEXT NOT NULL CHECK (SubjectKind IN ('words', 'phonologyExamples')),
            SubjectJson TEXT NULL,
            BaseAssessmentId TEXT NULL REFERENCES Assessments(AssessmentId),
            SelectionWordsPayload BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            ScopePayload BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            WorkDeltaPayload BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            LayerId INTEGER NULL REFERENCES ResultLayers(LayerId),
            CHECK ((SubjectKind = 'words' AND Kind != 'PhonologyExamples' AND SubjectJson IS NULL
                AND SelectionName IS NOT NULL AND (SelectionWordsJson IS NOT NULL OR SelectionWordsPayload IS NOT NULL) AND SelectionSha256 IS NOT NULL
                AND TokeniserName IS NOT NULL AND TokeniserVersion IS NOT NULL)
                OR (SubjectKind = 'phonologyExamples' AND Kind = 'PhonologyExamples' AND SubjectJson IS NOT NULL
                AND SelectionName IS NULL AND SelectionWordsJson IS NULL AND SelectionWordsPayload IS NULL AND SelectionSha256 IS NULL
                AND SelectionProvenanceJson IS NULL AND TokeniserName IS NULL AND TokeniserVersion IS NULL
                AND InvocationId IS NULL AND ReplacesAssessmentId IS NULL AND BaseAssessmentId IS NULL
                AND ScopePayload IS NULL AND WorkDeltaPayload IS NULL
                AND ProposalIntentDigest IS NULL AND OutcomeDigest IS NULL AND SemanticDigest IS NULL
                AND ModelFingerprint IS NULL AND Pipeline IS NULL AND DiagnosticCount IS NULL))
        );
        CREATE INDEX IX_Assessments_Proposal ON Assessments(ProposalId);
        CREATE INDEX IX_Assessments_Kind ON Assessments(Kind);
        CREATE INDEX IX_Assessments_BaseAssessmentId ON Assessments(BaseAssessmentId) WHERE BaseAssessmentId IS NOT NULL;
        CREATE INDEX IX_Assessments_SelectionWordsPayload ON Assessments(SelectionWordsPayload) WHERE SelectionWordsPayload IS NOT NULL;
        CREATE INDEX IX_Assessments_ScopePayload ON Assessments(ScopePayload) WHERE ScopePayload IS NOT NULL;
        CREATE INDEX IX_Assessments_WorkDeltaPayload ON Assessments(WorkDeltaPayload) WHERE WorkDeltaPayload IS NOT NULL;
        CREATE INDEX IX_Assessments_LayerId ON Assessments(LayerId) WHERE LayerId IS NOT NULL;

        CREATE TABLE AssessmentWordPayloads (
            Hash BLOB NOT NULL PRIMARY KEY,
            Payload BLOB NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE AssessmentWordSetBindings (
            AssessmentId TEXT NOT NULL PRIMARY KEY REFERENCES Assessments(AssessmentId),
            OwnerAssessmentId TEXT NOT NULL REFERENCES Assessments(AssessmentId)
        ) WITHOUT ROWID;
        CREATE INDEX IX_AssessmentWordSetBindings_Owner ON AssessmentWordSetBindings(OwnerAssessmentId);

        CREATE TABLE AssessedWords (
            AssessedWordId INTEGER PRIMARY KEY AUTOINCREMENT,
            AssessmentId TEXT NOT NULL REFERENCES Assessments(AssessmentId),
            OrdinalIndex INTEGER NOT NULL,
            Word TEXT NOT NULL,
            Outcome TEXT NOT NULL,
            ElapsedMs INTEGER NULL,
            RawSignature TEXT NULL,
            MorphologyJson BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            CorrectnessJson BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            ProjectStanding TEXT NULL,
            OccurrenceCount INTEGER NULL,
            ReadingGradesJson BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            AnalysisComparisonJson BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            MissedApprovedCount INTEGER NULL,
            MissedApprovedJson BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            IsIncomplete INTEGER NOT NULL DEFAULT 0 CHECK (IsIncomplete IN (0, 1)),
            Attempts INTEGER NULL,
            ParserWork INTEGER NULL,
            LowercaseOf TEXT NULL
        );
        CREATE INDEX IX_AssessedWords_Assessment ON AssessedWords(AssessmentId);
        CREATE INDEX IX_AssessedWords_Word ON AssessedWords(AssessmentId, Word);
        -- Payload foreign keys: deleting an unused payload looks each child column up, so each needs an index.
        CREATE INDEX IX_AssessedWords_MorphologyJson ON AssessedWords(MorphologyJson) WHERE MorphologyJson IS NOT NULL;
        CREATE INDEX IX_AssessedWords_CorrectnessJson ON AssessedWords(CorrectnessJson) WHERE CorrectnessJson IS NOT NULL;
        CREATE INDEX IX_AssessedWords_ReadingGradesJson ON AssessedWords(ReadingGradesJson) WHERE ReadingGradesJson IS NOT NULL;
        CREATE INDEX IX_AssessedWords_AnalysisComparisonJson ON AssessedWords(AnalysisComparisonJson) WHERE AnalysisComparisonJson IS NOT NULL;
        CREATE INDEX IX_AssessedWords_MissedApprovedJson ON AssessedWords(MissedApprovedJson) WHERE MissedApprovedJson IS NOT NULL;

        CREATE TABLE ParsedAnalyses (
            AssessedWordId INTEGER NOT NULL REFERENCES AssessedWords(AssessedWordId),
            OrdinalIndex INTEGER NOT NULL,
            CategoryGuid TEXT NULL,
            MorphemeGuidsJson TEXT NOT NULL,
            RootIndex INTEGER NOT NULL,
            IdentityDigest TEXT NOT NULL
        );
        CREATE INDEX IX_ParsedAnalyses_Word ON ParsedAnalyses(AssessedWordId);

        CREATE TABLE AssessmentPins (
            AssessmentId TEXT NOT NULL REFERENCES Assessments(AssessmentId),
            PinnedBy TEXT NOT NULL,
            PinnedUtc TEXT NOT NULL,
            PRIMARY KEY (AssessmentId, PinnedBy)
        );

        CREATE TABLE Reports (
            ReportId TEXT PRIMARY KEY,
            ProposalId TEXT NULL REFERENCES Proposals(ProposalId),
            AssessmentId TEXT NULL REFERENCES Assessments(AssessmentId),
            ReportJson TEXT NOT NULL,
            EvidenceJson TEXT NULL,
            CreatedUtc TEXT NOT NULL,
            Kind TEXT NULL,
            RenderedText TEXT NULL
        );

        """;

    // Words as layers: a later row wins, and a LayerId is never reused, so a child is above its base.
    internal const string WordLayerDdl = """
        CREATE TABLE ResultLayers (
            LayerId INTEGER PRIMARY KEY AUTOINCREMENT,
            BaseLayerId INTEGER NULL REFERENCES ResultLayers(LayerId)
        );
        CREATE INDEX IX_ResultLayers_Base ON ResultLayers(BaseLayerId) WHERE BaseLayerId IS NOT NULL;

        CREATE TABLE Morphs (MorphId INTEGER PRIMARY KEY, MorphJson TEXT NOT NULL);
        CREATE TABLE Judgements (JudgementId INTEGER PRIMARY KEY, JudgementJson TEXT NOT NULL);

        CREATE TABLE WordResults (
            LayerId INTEGER NOT NULL REFERENCES ResultLayers(LayerId),
            Word TEXT NOT NULL,
            Ordinal INTEGER NOT NULL,
            Ending INTEGER NOT NULL,
            ElapsedMs INTEGER NULL,
            ParserWork INTEGER NULL,
            Readings BLOB NULL,
            JudgementId INTEGER NOT NULL REFERENCES Judgements(JudgementId),
            ExtraJson TEXT NULL,
            PRIMARY KEY (LayerId, Word)
        ) WITHOUT ROWID;

        """;

    private const string JobDdl = """
        CREATE TABLE Jobs (
            JobId TEXT PRIMARY KEY,
            ProjectKey TEXT NOT NULL,
            Kind TEXT NOT NULL,
            Status TEXT NOT NULL,
            Attempt INTEGER NOT NULL DEFAULT 1 CHECK (Attempt > 0),
            LineageId TEXT NOT NULL,
            ResultJson TEXT NULL,
            ProgressJson TEXT NULL,
            CancellationRequested INTEGER NOT NULL DEFAULT 0 CHECK (CancellationRequested IN (0, 1)),
            CreatedUtc TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL,
            Version INTEGER NOT NULL DEFAULT 0 CHECK (Version >= 0),
            DryRunPublished INTEGER NOT NULL DEFAULT 0 CHECK (DryRunPublished IN (0, 1)),
            FailureCategory TEXT NOT NULL DEFAULT 'none',
            NotBeforeUtc TEXT NULL,
            ArchivedUtc TEXT NULL,
            OwnerId TEXT NULL,
            ClaimToken TEXT NULL,
            LeaseUntilUtc TEXT NULL,
            HeartbeatUtc TEXT NULL,
            QueueOrder REAL NOT NULL DEFAULT (CAST((julianday('now') - 2440587.5) * 86400000.0 AS REAL)),
            TrialProposalId TEXT NULL,
            TrialSample TEXT NULL
        );
        CREATE UNIQUE INDEX IX_Jobs_Lineage_Attempt ON Jobs(LineageId, Attempt);
        CREATE INDEX IX_Jobs_Status_Updated ON Jobs(Status, UpdatedUtc);
        CREATE INDEX IX_Jobs_Lease ON Jobs(Status, LeaseUntilUtc);
        CREATE INDEX IX_Jobs_QueueOrder ON Jobs(QueueOrder);

        -- A job's input and published Dry Run, which for a large Proposal run to hundreds of megabytes a row,
        -- live beside the job so that reading, listing or scanning Jobs never reads them. Read one by JobId.
        CREATE TABLE JobPayloads (
            JobId TEXT PRIMARY KEY REFERENCES Jobs(JobId) ON DELETE CASCADE,
            InputJson TEXT NOT NULL,
            DryRunJson TEXT NULL
        );

        """;

    private const string BaselineDdl = """
        CREATE TABLE Baselines (
            ProjectKey TEXT PRIMARY KEY,
            ProjectIdentity TEXT NOT NULL,
            SemanticSnapshotDigest TEXT NOT NULL,
            ProjectionVersion TEXT NOT NULL,
            CapturedUtc TEXT NOT NULL,
            BundleDigest TEXT NOT NULL,
            CapturedHostSessionId TEXT NULL,
            CapturedEditGeneration INTEGER NULL,
            RootDirectory TEXT NOT NULL,
            FwDataPath TEXT NOT NULL,
            PublishedUtc TEXT NOT NULL,
            SourceLastWriteUtc TEXT NOT NULL,
            CHECK ((CapturedHostSessionId IS NULL) = (CapturedEditGeneration IS NULL)),
            CHECK (CapturedEditGeneration IS NULL OR CapturedEditGeneration >= 0)
        );

        CREATE TABLE BaselineSummaries (
            ProjectKey TEXT PRIMARY KEY REFERENCES Baselines(ProjectKey),
            SummaryJson TEXT NOT NULL
        );
        """;

    private const string BaselineTextWordsDdl = """
        CREATE TABLE BaselineTextWords (
            ProjectKey TEXT NOT NULL REFERENCES Baselines(ProjectKey),
            TextId TEXT NOT NULL,
            BundleDigest TEXT NOT NULL,
            TextJson TEXT NOT NULL,
            PRIMARY KEY (ProjectKey, TextId)
        );

        CREATE TABLE BaselineTextWordforms (
            ProjectKey TEXT NOT NULL REFERENCES Baselines(ProjectKey),
            WordformId TEXT NOT NULL,
            BundleDigest TEXT NOT NULL,
            WordformJson TEXT NOT NULL,
            PRIMARY KEY (ProjectKey, WordformId)
        );
        """;

    private const string BaselineTextReadIndexDdl = """
        CREATE TABLE BaselineTextReadIndex (
            ProjectKey TEXT NOT NULL REFERENCES Baselines(ProjectKey),
            TextId TEXT NOT NULL,
            BundleDigest TEXT NOT NULL,
            IndexJson TEXT NOT NULL,
            PRIMARY KEY (ProjectKey, TextId)
        );
        """;

    private const string ProgressDdl = """
        CREATE TABLE ProgressState (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            Revision TEXT NOT NULL,
            ContentRevision TEXT NOT NULL,
            JudgementRevision TEXT NOT NULL,
            SourceLastWriteUtc TEXT NOT NULL,
            PendingReceiptId TEXT NULL,
            TotalsJson TEXT NOT NULL,
            ExcludedJson TEXT NOT NULL,
            SourceIdentityJson TEXT NULL
        );
        CREATE TABLE ProgressTexts (
            TextId TEXT PRIMARY KEY,
            Title TEXT NOT NULL,
            CountsJson TEXT NOT NULL,
            IncidenceJson TEXT NOT NULL,
            ExcludedJson TEXT NOT NULL
        );
        """;

    private const string RetainedInvocationDdl = """
        CREATE TABLE RetainedInvocations (
            InvocationId TEXT PRIMARY KEY,
            ProjectKey TEXT NOT NULL,
            BaselineToken TEXT NOT NULL,
            BaselineRootDirectory TEXT NOT NULL,
            BaselineFwDataPath TEXT NOT NULL,
            BaselineSourceLastWriteUtc TEXT NOT NULL,
            BaselinePublishedUtc TEXT NOT NULL,
            SavedUtc TEXT NOT NULL,
            SelectionDescriptorJson TEXT NOT NULL,
            SelectionDescriptorSha256 TEXT NOT NULL,
            ExpectedKindsJson TEXT NOT NULL,
            Assessor TEXT NOT NULL,
            ScopeJson TEXT NOT NULL,
            ScopeDigest TEXT NOT NULL,
            ArtifactInvocationId TEXT NOT NULL REFERENCES AssessmentInvocations(InvocationId),
            SelectionDescriptorPayload BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            ScopePayload BLOB NULL REFERENCES AssessmentWordPayloads(Hash)
        );
        CREATE INDEX IX_RetainedInvocations_Project ON RetainedInvocations(ProjectKey);
        CREATE INDEX IX_RetainedInvocations_SelectionDescriptorPayload
            ON RetainedInvocations(SelectionDescriptorPayload) WHERE SelectionDescriptorPayload IS NOT NULL;
        CREATE INDEX IX_RetainedInvocations_ScopePayload
            ON RetainedInvocations(ScopePayload) WHERE ScopePayload IS NOT NULL;

        CREATE TABLE RetainedInvocationMembers (
            InvocationId TEXT NOT NULL REFERENCES RetainedInvocations(InvocationId),
            Kind TEXT NOT NULL,
            AssessmentId TEXT NOT NULL REFERENCES Assessments(AssessmentId),
            PRIMARY KEY (InvocationId, Kind),
            UNIQUE (AssessmentId)
        );
        CREATE INDEX IX_RetainedInvocationMembers_Assessment ON RetainedInvocationMembers(AssessmentId);
        """;

    private const string GrammarCheckDdl = """
        CREATE TABLE GrammarChecks (
            BaselineToken TEXT NOT NULL,
            ProposalId TEXT NULL,
            IntentDigest TEXT NULL,
            SelectionSha256 TEXT NOT NULL,
            ParserStamp TEXT NULL,
            ResponseGzip BLOB NOT NULL,
            CheckedUtc TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IX_GrammarChecks_Project ON GrammarChecks(BaselineToken) WHERE ProposalId IS NULL;
        CREATE UNIQUE INDEX IX_GrammarChecks_Proposal
            ON GrammarChecks(BaselineToken, ProposalId, IntentDigest) WHERE ProposalId IS NOT NULL;
        """;

    private const string PendingChangeFitDdl = """
        CREATE TABLE PendingChangeFits (
            DraftRevision TEXT NOT NULL,
            ProjectLastWriteUtcTicks INTEGER NOT NULL,
            BaselineIdentity TEXT NOT NULL,
            FitSummaryJson TEXT NOT NULL,
            PRIMARY KEY (DraftRevision, ProjectLastWriteUtcTicks, BaselineIdentity)
        );
        """;

    private const string ProposalDifferenceDdl = """
        CREATE TABLE ProposalDifferences (
            DifferenceId TEXT PRIMARY KEY,
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            TrialJobId TEXT NOT NULL,
            BeforeAssessmentId TEXT NOT NULL,
            AfterAssessmentId TEXT NOT NULL,
            TextId TEXT NOT NULL,
            Reference TEXT NOT NULL,
            BaselineToken TEXT NOT NULL,
            SummaryJson TEXT NOT NULL,
            SummaryDigest TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            WordDetailDroppedUtc TEXT
        );
        -- A Proposal keeps one Difference per Text and reference; a new one replaces only that one.
        CREATE UNIQUE INDEX IX_ProposalDifferences_ProposalText ON ProposalDifferences(ProposalId, TextId, Reference);

        CREATE TABLE ProposalDifferenceCases (
            DifferenceId TEXT NOT NULL REFERENCES ProposalDifferences(DifferenceId) ON DELETE CASCADE,
            CaseKey TEXT NOT NULL,
            Word TEXT NOT NULL,
            OccurrenceCount INTEGER NOT NULL CHECK (OccurrenceCount >= 0),
            BeforeState TEXT NOT NULL,
            AfterState TEXT NOT NULL,
            CouldBeBad INTEGER NOT NULL CHECK (CouldBeBad IN (0, 1)),
            FactsJson TEXT NOT NULL,
            FactsDigest TEXT NOT NULL,
            PRIMARY KEY (DifferenceId, CaseKey)
        );

        CREATE TABLE ProposalDifferenceOccurrences (
            DifferenceId TEXT NOT NULL REFERENCES ProposalDifferences(DifferenceId) ON DELETE CASCADE,
            TextId TEXT NOT NULL,
            SegmentId TEXT NOT NULL,
            OccurrenceIndex INTEGER NOT NULL CHECK (OccurrenceIndex >= 0),
            LineNumber INTEGER NOT NULL,
            CaseKey TEXT NOT NULL,
            PRIMARY KEY (DifferenceId, TextId, SegmentId, OccurrenceIndex)
        );
        CREATE INDEX IX_ProposalDifferenceOccurrences_Order
            ON ProposalDifferenceOccurrences(DifferenceId, TextId, LineNumber, OccurrenceIndex);

        CREATE TABLE ProposalDifferenceBuckets (
            DifferenceId TEXT NOT NULL REFERENCES ProposalDifferences(DifferenceId) ON DELETE CASCADE,
            CaseKey TEXT NOT NULL,
            Bucket TEXT NOT NULL,
            PRIMARY KEY (DifferenceId, CaseKey, Bucket)
        );
        CREATE INDEX IX_ProposalDifferenceBuckets_Bucket ON ProposalDifferenceBuckets(DifferenceId, Bucket, CaseKey);
        """;

    private const string ReviewReportDdl = """
        CREATE TABLE ReviewReports (
            ReportId TEXT PRIMARY KEY,
            ProjectKey TEXT NOT NULL,
            ProposalId TEXT NOT NULL REFERENCES Proposals(ProposalId),
            TrialJobId TEXT NOT NULL,
            ManifestDigest TEXT NOT NULL,
            SummaryJson TEXT NOT NULL,
            SummaryDigest TEXT NOT NULL,
            InputReferencesJson TEXT NOT NULL,
            DetailAvailable INTEGER NOT NULL,
            DetailBytes INTEGER NOT NULL,
            CreatedUtc TEXT NOT NULL,
            IsDeltaIndexed INTEGER NOT NULL DEFAULT 0 CHECK (IsDeltaIndexed IN (0, 1)),
            ProvenanceJson TEXT NULL
        );
        CREATE UNIQUE INDEX IX_ReviewReports_ProjectManifest ON ReviewReports(ProjectKey, ManifestDigest);
        CREATE TABLE ReviewReportCases (
            ReportId TEXT NOT NULL REFERENCES ReviewReports(ReportId) ON DELETE CASCADE,
            CaseKey TEXT NOT NULL,
            WordKey TEXT NOT NULL,
            Word TEXT NOT NULL,
            WritingSystemId TEXT,
            WordSort BLOB NOT NULL,
            WritingSystemSort BLOB NOT NULL,
            FactsJson TEXT NOT NULL,
            PRIMARY KEY (ReportId, CaseKey)
        );
        CREATE INDEX IX_ReviewReportCases_Order ON ReviewReportCases(ReportId, WordSort, WritingSystemSort, CaseKey);
        CREATE TABLE ReviewReportMemberships (
            ReportId TEXT NOT NULL REFERENCES ReviewReports(ReportId) ON DELETE CASCADE,
            CaseKey TEXT NOT NULL,
            Ordinal INTEGER NOT NULL,
            SetId TEXT NOT NULL,
            Role TEXT NOT NULL,
            CellId TEXT,
            VariantId TEXT,
            FactsJson TEXT NOT NULL,
            PRIMARY KEY (ReportId, CaseKey, Ordinal)
        );
        CREATE INDEX IX_ReviewReportMemberships_Cell
            ON ReviewReportMemberships(ReportId, Role, SetId, CellId, CaseKey, Ordinal);
        CREATE TABLE ReviewReportEvents (
            ReportId TEXT NOT NULL REFERENCES ReviewReports(ReportId) ON DELETE CASCADE,
            CaseKey TEXT NOT NULL,
            Ordinal INTEGER NOT NULL,
            FactsJson TEXT NOT NULL,
            PayloadHash BLOB NULL REFERENCES AssessmentWordPayloads(Hash),
            PRIMARY KEY (ReportId, CaseKey, Ordinal)
        );
        CREATE INDEX IX_ReviewReportEvents_PayloadHash
            ON ReviewReportEvents(PayloadHash) WHERE PayloadHash IS NOT NULL;
        """;

    private const string RequestDdl = """
        CREATE TABLE Requests (
            RequestId TEXT PRIMARY KEY,
            TargetKind TEXT NOT NULL CHECK (TargetKind IN ('word', 'warning', 'matrix-cell')),
            TargetId TEXT NOT NULL,
            TargetLabel TEXT NOT NULL,
            Note TEXT NULL,
            Status TEXT NOT NULL DEFAULT 'open' CHECK (Status IN ('open', 'answered', 'withdrawn')),
            CreatedUtc TEXT NOT NULL,
            ClosedUtc TEXT NULL,
            AskedAgainOf TEXT NULL
        );
        CREATE INDEX IX_Requests_Status ON Requests(Status, CreatedUtc);
        """;

    private const string HypothesisDdl = """
        CREATE TABLE Hypotheses (
            HypothesisId TEXT PRIMARY KEY,
            Seq INTEGER NOT NULL,
            Pattern TEXT NULL,
            Statement TEXT NOT NULL,
            Mechanism TEXT NOT NULL,
            ChangeText TEXT NOT NULL,
            Environment TEXT NOT NULL DEFAULT '',
            HostClass TEXT NOT NULL DEFAULT '',
            Slot TEXT NOT NULL DEFAULT '',
            Neighbour TEXT NULL,
            PredictionsJson TEXT NOT NULL DEFAULT '[]',
            Falsifier TEXT NULL,
            Exceptions TEXT NULL,
            ObjectsAdded INTEGER NULL,
            AttestedTypesGained INTEGER NULL,
            QuestionsJson TEXT NOT NULL DEFAULT '[]',
            Status TEXT NOT NULL DEFAULT 'proposed' CHECK (Status IN ('proposed', 'passed', 'failed', 'superseded')),
            Decision TEXT NULL,
            SupersededBy TEXT NULL,
            GdrId TEXT NULL,
            GdrSection TEXT NULL,
            GdrNone TEXT NULL,
            SealedVerdict TEXT NULL CHECK (SealedVerdict IS NULL OR SealedVerdict IN ('match', 'mismatch')),
            VerdictSource TEXT NULL,
            WordQuestionsAsked INTEGER NULL,
            ObjectsBefore INTEGER NULL,
            TypesBefore INTEGER NULL,
            ObjectsAfter INTEGER NULL,
            TypesAfter INTEGER NULL,
            AgentHours REAL NULL,
            AlternativeHours REAL NULL,
            CreatedUtc TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        -- NOCASE so the neighbour check seeks the index instead of scanning the table.
        CREATE INDEX IX_Hypotheses_Shape ON Hypotheses(
            ChangeText COLLATE NOCASE, Environment COLLATE NOCASE, HostClass COLLATE NOCASE, Slot COLLATE NOCASE);
        CREATE INDEX IX_Hypotheses_Seq ON Hypotheses(Seq);
        CREATE INDEX IX_Hypotheses_StatusSeq ON Hypotheses(Status, Seq);
        CREATE TABLE HypothesisProposals (
            HypothesisId TEXT NOT NULL,
            ProposalId TEXT NOT NULL,
            LinkedUtc TEXT NOT NULL,
            PRIMARY KEY (HypothesisId, ProposalId)
        );
        CREATE INDEX IX_HypothesisProposals_Proposal ON HypothesisProposals(ProposalId);
        CREATE TABLE HypothesisTests (
            HypothesisId TEXT NOT NULL,
            TestNumber INTEGER NOT NULL,
            Verdict TEXT NOT NULL CHECK (Verdict IN ('PASS', 'FAIL', 'UNDECIDED')),
            PredictedForms INTEGER NOT NULL,
            RuleHits INTEGER NOT NULL,
            ControlHitsJson TEXT NOT NULL,
            Margin INTEGER NOT NULL,
            TrialAttestedLosses INTEGER NULL,
            TrialNewReadings INTEGER NULL,
            TrialWorkSteps INTEGER NULL,
            Command TEXT NULL,
            RecordedUtc TEXT NOT NULL,
            PRIMARY KEY (HypothesisId, TestNumber)
        );
        """;

    private const string ReviewMarkDdl = """
        CREATE TABLE ReviewMarks (
            ProposalId TEXT NOT NULL,
            EntryKey TEXT NOT NULL,
            ContentDigest TEXT NOT NULL,
            EvidenceDigest TEXT NOT NULL,
            LookedAtUtc TEXT NOT NULL,
            PRIMARY KEY (ProposalId, EntryKey)
        );
        """;

    private const string ReadOccurrenceDdl = """
        CREATE TABLE ReadOccurrences (
            TextId TEXT NOT NULL,
            ParagraphId TEXT NOT NULL,
            SegmentId TEXT NOT NULL,
            WordIndex INTEGER NOT NULL CHECK (WordIndex >= 0),
            FingerprintJson TEXT NOT NULL,
            PRIMARY KEY (TextId, ParagraphId, SegmentId, WordIndex)
        );
        """;

    private const string ParsimonyBundleDdl = """
        CREATE TABLE ParsimonyBundles (
            BundleId TEXT PRIMARY KEY,
            BaselineTokenJson TEXT NOT NULL,
            ProjectKey TEXT NOT NULL,
            BaselineDigest TEXT NOT NULL,
            MaterialKey TEXT NOT NULL,
            EvidenceDirectory TEXT NOT NULL,
            GrammarFactsPath TEXT NOT NULL,
            EvidencePath TEXT NOT NULL,
            BaselineRootDirectory TEXT NOT NULL,
            InputKind TEXT NOT NULL CHECK (InputKind IN ('baseline','candidate')),
            CandidateIdentity TEXT NULL,
            ModelFingerprint TEXT NOT NULL,
            GrammarFactsSchemaVersion INTEGER NOT NULL CHECK (GrammarFactsSchemaVersion > 0),
            GrammarFactsSha256 TEXT NOT NULL,
            EvidenceSchemaVersion INTEGER NOT NULL CHECK (EvidenceSchemaVersion > 0),
            EvidenceSha256 TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            State TEXT NOT NULL CHECK (State IN ('available','deleting','missing','corrupt')) DEFAULT 'available',
            UnavailableReason TEXT NULL,
            CHECK ((InputKind = 'candidate') = (CandidateIdentity IS NOT NULL))
        );
        CREATE INDEX IX_ParsimonyBundles_ProjectCreated ON ParsimonyBundles(ProjectKey, CreatedUtc);
        """;

    private const string ParsimonyBundleLifetimeDdl = """
        CREATE TABLE ParsimonyFrozenViews (
            BundleId TEXT NOT NULL REFERENCES ParsimonyBundles(BundleId) ON DELETE CASCADE,
            ViewCode TEXT NOT NULL,
            FilterDigest TEXT NOT NULL,
            ViewVersion INTEGER NOT NULL CHECK (ViewVersion > 0),
            ItemsDigest TEXT NOT NULL,
            RowCount INTEGER NOT NULL CHECK (RowCount >= 0),
            ResultJson TEXT NOT NULL,
            PRIMARY KEY (BundleId, ViewCode, FilterDigest)
        );

        CREATE TABLE ParsimonyBundleReferences (
            BundleId TEXT NOT NULL REFERENCES ParsimonyBundles(BundleId) ON DELETE CASCADE,
            ReferenceKind TEXT NOT NULL,
            ReferenceId TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            PRIMARY KEY (BundleId, ReferenceKind, ReferenceId)
        );

        CREATE TABLE ParsimonyReaderLeases (
            LeaseId TEXT PRIMARY KEY,
            BundleId TEXT NOT NULL REFERENCES ParsimonyBundles(BundleId) ON DELETE CASCADE,
            OwnerId TEXT NOT NULL,
            CreatedUtc TEXT NOT NULL,
            HeartbeatUtc TEXT NOT NULL,
            ExpiresUtc TEXT NOT NULL
        );
        CREATE INDEX IX_ParsimonyReaderLeases_BundleExpiry ON ParsimonyReaderLeases(BundleId, ExpiresUtc);

        CREATE TABLE ParsimonyBuildClaims (
            BundleId TEXT PRIMARY KEY,
            ProjectKey TEXT NOT NULL,
            JobId TEXT NOT NULL,
            ClaimToken TEXT NOT NULL,
            BaselineRootDirectory TEXT NOT NULL,
            WorkingDirectory TEXT NOT NULL,
            StagingDirectory TEXT NULL,
            FinalDirectory TEXT NULL,
            CreatedUtc TEXT NOT NULL
        );
        CREATE INDEX IX_ParsimonyBuildClaims_Project ON ParsimonyBuildClaims(ProjectKey);

        CREATE TABLE CurrentParsimonyBundles (
            ProjectKey TEXT NOT NULL,
            InputKind TEXT NOT NULL CHECK (InputKind IN ('baseline','candidate')),
            BundleId TEXT NOT NULL REFERENCES ParsimonyBundles(BundleId) ON DELETE CASCADE,
            PRIMARY KEY (ProjectKey, InputKind)
        );
        """;

    private const string PhonologyExampleDdl = """
        CREATE TABLE PhonologyExampleSets (
            SetId TEXT PRIMARY KEY,
            Name TEXT NOT NULL,
            CurrentRevisionId TEXT NOT NULL,
            FOREIGN KEY (SetId, CurrentRevisionId)
                REFERENCES PhonologyExampleSetRevisions(SetId, RevisionId) DEFERRABLE INITIALLY DEFERRED
        );
        CREATE UNIQUE INDEX IX_PhonologyExampleSets_Name ON PhonologyExampleSets(Name);

        CREATE TABLE PhonologyExampleSetRevisions (
            RevisionId TEXT PRIMARY KEY,
            SetId TEXT NOT NULL REFERENCES PhonologyExampleSets(SetId),
            RevisionNumber INTEGER NOT NULL CHECK (RevisionNumber > 0),
            ExecutableSha256 TEXT NOT NULL,
            CitedRevisionSha256 TEXT NOT NULL,
            ExampleCount INTEGER NOT NULL CHECK (ExampleCount BETWEEN 1 AND 500),
            ProposalId TEXT NULL REFERENCES Proposals(ProposalId),
            SavedUtc TEXT NOT NULL,
            UNIQUE (SetId, RevisionId)
        );
        CREATE UNIQUE INDEX IX_PhonologyExampleSetRevisions_SetRevision
            ON PhonologyExampleSetRevisions(SetId, RevisionNumber);

        CREATE TABLE PhonologyExamples (
            RevisionId TEXT NOT NULL REFERENCES PhonologyExampleSetRevisions(RevisionId),
            Ordinal INTEGER NOT NULL CHECK (Ordinal >= 0),
            ExampleId TEXT NOT NULL,
            Underlying TEXT NOT NULL,
            ExpectedJson TEXT NOT NULL,
            ContextJson TEXT NOT NULL,
            CitationJson TEXT NULL,
            PRIMARY KEY (RevisionId, Ordinal),
            UNIQUE (RevisionId, ExampleId),
            UNIQUE (RevisionId, Ordinal, ExampleId)
        );
        CREATE UNIQUE INDEX IX_PhonologyExamples_RevisionExampleId ON PhonologyExamples(RevisionId, ExampleId);

        CREATE TRIGGER TR_PhonologyExamples_Complete
        BEFORE INSERT ON PhonologyExamples
        WHEN (SELECT COUNT(*) FROM PhonologyExamples WHERE RevisionId = NEW.RevisionId) >=
             (SELECT ExampleCount FROM PhonologyExampleSetRevisions WHERE RevisionId = NEW.RevisionId)
        BEGIN
            SELECT RAISE(ABORT, 'Example Set revision is complete');
        END;

        CREATE TRIGGER TR_PhonologyExampleSets_NameImmutable
        BEFORE UPDATE OF Name ON PhonologyExampleSets
        BEGIN
            SELECT RAISE(ABORT, 'Example Set names are immutable');
        END;

        CREATE TRIGGER TR_PhonologyExampleSetRevisions_ImmutableUpdate
        BEFORE UPDATE ON PhonologyExampleSetRevisions
        BEGIN
            SELECT RAISE(ABORT, 'Example Set revisions are immutable');
        END;

        CREATE TRIGGER TR_PhonologyExampleSetRevisions_ImmutableDelete
        BEFORE DELETE ON PhonologyExampleSetRevisions
        BEGIN
            SELECT RAISE(ABORT, 'Example Set revisions are immutable');
        END;

        CREATE TRIGGER TR_PhonologyExamples_ImmutableUpdate
        BEFORE UPDATE ON PhonologyExamples
        BEGIN
            SELECT RAISE(ABORT, 'Example Set examples are immutable');
        END;

        CREATE TRIGGER TR_PhonologyExamples_ImmutableDelete
        BEFORE DELETE ON PhonologyExamples
        BEGIN
            SELECT RAISE(ABORT, 'Example Set examples are immutable');
        END;
        """;

    private const string BeforeAssessmentBindingDdl = """
        CREATE TABLE BeforeAssessmentBinding (
            Id INTEGER PRIMARY KEY,
            AssessmentId TEXT NOT NULL REFERENCES Assessments(AssessmentId),
            SemanticIdentityJson TEXT NOT NULL
        );
        """;

    private const string PhonologyAssessmentDdl = """
        CREATE TABLE PhonologyAssessmentBindings (
            AssessmentId TEXT NOT NULL PRIMARY KEY REFERENCES Assessments(AssessmentId),
            RevisionId TEXT NOT NULL REFERENCES PhonologyExampleSetRevisions(RevisionId),
            HeaderJson TEXT NOT NULL,
            UNIQUE (AssessmentId, RevisionId)
        );
        CREATE TABLE PhonologyAssessmentRows (
            AssessmentId TEXT NOT NULL,
            RevisionId TEXT NOT NULL,
            Ordinal INTEGER NOT NULL CHECK (Ordinal >= 0),
            ExampleId TEXT NOT NULL,
            EvidenceJson TEXT NOT NULL,
            SummaryJson TEXT NOT NULL,
            PRIMARY KEY (AssessmentId, Ordinal),
            UNIQUE (AssessmentId, ExampleId),
            FOREIGN KEY (AssessmentId, RevisionId) REFERENCES PhonologyAssessmentBindings(AssessmentId, RevisionId),
            FOREIGN KEY (RevisionId, Ordinal, ExampleId) REFERENCES PhonologyExamples(RevisionId, Ordinal, ExampleId)
        );
        CREATE TABLE PhonologyAssessmentDependencies (
            AssessmentId TEXT NOT NULL REFERENCES PhonologyAssessmentBindings(AssessmentId),
            Ordinal INTEGER NOT NULL CHECK (Ordinal >= 0),
            Path TEXT NOT NULL,
            Sha256 TEXT NOT NULL,
            PRIMARY KEY (AssessmentId, Ordinal),
            UNIQUE (AssessmentId, Path)
        );
        """;
    private const string QueryDdl = """
        CREATE TABLE query_snapshot (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            TrialId TEXT NOT NULL,
            GrammarHash TEXT NOT NULL,
            BundleId TEXT NOT NULL,
            WritingSystem TEXT NOT NULL,
            GraphemesJson TEXT NOT NULL,
            UnresolvedVariants INTEGER NOT NULL,
            SourceWriteTicks INTEGER NOT NULL,
            TrialCreatedUtc TEXT NOT NULL,
            TrialQueueOrder REAL NOT NULL,
            CoverageJson TEXT NOT NULL
        );
        CREATE TABLE query_forms (Ordinal INTEGER PRIMARY KEY, RowJson TEXT NOT NULL);
        CREATE TABLE query_stems (Ordinal INTEGER PRIMARY KEY, RowJson TEXT NOT NULL);
        CREATE TABLE query_uses (Ordinal INTEGER PRIMARY KEY, TargetKind TEXT NOT NULL, RowJson TEXT NOT NULL);
        CREATE TABLE query_objects (Ordinal INTEGER PRIMARY KEY, RowJson TEXT NOT NULL);
        """;

}
