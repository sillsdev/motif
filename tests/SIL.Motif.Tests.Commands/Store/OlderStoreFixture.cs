using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// An older project store built from <c>older-store.sql</c>, a fixed DDL that is never edited for a schema bump, seeded with
/// Proposals (one holding a Draft), a Receipt, and the Trial, Baseline and Difference rows an upgrade must drop.
/// </summary>
internal static class OlderStoreFixture
{
    /// <summary>The schema number the fixed DDL stands for; it only has to differ from the current one.</summary>
    public const int Schema = 91;

    public static void Create(string path, ProjectLocator project, bool withoutDraftColumns = false)
    {
        using var db = Open(path);
        Execute(db, "PRAGMA foreign_keys = OFF;");
        using var stream = typeof(OlderStoreFixture).Assembly.GetManifestResourceStream("SIL.Motif.Tests.Commands.Store.older-store.sql")
            ?? throw new InvalidOperationException("older-store.sql is not embedded.");
        using var reader = new StreamReader(stream);
        var ddl = reader.ReadToEnd();
        if (withoutDraftColumns)
            ddl = ddl.Replace("    ArchivedUtc TEXT NULL,\n    DraftName TEXT NULL,\n    DraftJson TEXT NULL,\n    Role TEXT NULL CHECK (Role IS NULL OR Role = 'pending-changes'),\n    RequestId TEXT NULL,\n    CreatedBy TEXT NULL\n",
                "    ArchivedUtc TEXT NULL\n", StringComparison.Ordinal)
                .Replace("CREATE UNIQUE INDEX IX_Proposals_DraftName ON Proposals(DraftName);", "", StringComparison.Ordinal)
                .Replace("CREATE UNIQUE INDEX IX_Proposals_OpenRole ON Proposals(Role) WHERE DraftName IS NOT NULL;", "", StringComparison.Ordinal);
        Execute(db, ddl + $"PRAGMA application_id = {MotifSchema.ApplicationId}; PRAGMA user_version = {Schema};");
        Execute(db, "INSERT INTO MotifMetadata (Id, FullFwDataPath, FieldWorksProjectIdentity, MinimumWorkerVersion, CreatedUtc) " +
            "VALUES (1, $path, $identity, '0.1', '2020');", ("$path", project.FullFwDataPath), ("$identity", project.FieldWorksProjectIdentity));
        Execute(db, """
            INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status, Label, AnchorJson)
                VALUES ('p-applied', 'sha256:a', 'applied', 'first', 'computed'), ('p-open', 'sha256:b', 'proposed', 'second', 'computed');
            INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc)
                VALUES ('p-applied', 'sha256:a', X'00FF10EE', '2020-01-01'), ('p-open', 'sha256:b', X'01020304', '2020-01-02');
            INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ('r1', 'p-applied', 'sha256:a', '{"applied":true}', '2020-01-03');
            INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc)
                VALUES ('j1', 'k', 'trial', 'done', 'l1', '2020', '2020');
            INSERT INTO JobPayloads (JobId, InputJson) VALUES ('j1', '{}');
            INSERT INTO ProposalDifferences (DifferenceId, ProposalId, TrialJobId, BeforeAssessmentId, AfterAssessmentId, TextId, Reference,
                BaselineToken, SummaryJson, SummaryDigest, CreatedUtc)
                VALUES ('d-open', 'p-open', 'j1', 'b', 'a', 't1', 'human', 'tok', '{}', 'x', '2020-02-01');
            INSERT INTO ProposalDifferenceCases (DifferenceId, CaseKey, Word, OccurrenceCount, BeforeState, AfterState, CouldBeBad, FactsJson, FactsDigest)
                VALUES ('d-open', 'c1', 'mutu', 2, 'parsed', 'parsed', 1, '{}', 'fd');
            INSERT INTO ProposalDifferenceOccurrences (DifferenceId, TextId, SegmentId, OccurrenceIndex, LineNumber, CaseKey)
                VALUES ('d-open', 't1', 's1', 0, 4, 'c1');
            INSERT INTO ProposalDifferenceBuckets (DifferenceId, CaseKey, Bucket) VALUES ('d-open', 'c1', 'improved');
            """);
        Execute(db, "INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion, CapturedUtc, " +
            "BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc) VALUES ('k', 'id', 'd', '" +
            SIL.Motif.Model.Snapshot.SnapshotFields.ProjectionVersion + "', '2020', 'b', '/r', '/r/p.fwdata', '2020', '2020');");
        if (!withoutDraftColumns)
            Execute(db, "UPDATE Proposals SET DraftName = 'my-draft', DraftJson = '{\"edits\":[1,2]}', Role = 'pending-changes', " +
                "RequestId = 'req-1', CreatedBy = 'agent' WHERE ProposalId = 'p-open';");
        Execute(db, """
            INSERT INTO ProposalComments (CommentId, ProposalId, Kind, PersonName, Text, CreatedUtc)
                VALUES (7, 'p-open', 'standard', 'Ana', 'Please look again', '2020-03-01'), (8, 'p-open', 'system', '', 'recorded', '2020-03-02');
            INSERT INTO ProposalPictures (PictureId, ProposalId, CommentId, MediaType, Width, Height, Bytes, CreatedUtc)
                VALUES (3, 'p-open', 7, 'image/png', 2, 2, X'89504E47', '2020-03-01');
            INSERT INTO ProposalRationaleRevisions (ProposalId, Text, PersonName, CreatedUtc)
                VALUES ('p-open', 'first reason', 'Ana', '2020-03-01'), ('p-open', 'second reason', 'Ana', '2020-03-05');
            INSERT INTO BacklogItems (ItemId, Seq, Title, Position, CreatedBy, CreatedUtc, UpdatedBy, UpdatedUtc)
                VALUES ('b1', 1, 'Plan the plural', 1, 'agent', '2020', 'agent', '2020');
            INSERT INTO BacklogLabels (Name, Description) VALUES ('plural', 'plural work');
            INSERT INTO BacklogOwnerLabels (OwnerId, Label) VALUES ('b1', 'plural');
            INSERT INTO BacklogLinks (OwnerId, Kind, Ref, CreatedBy, CreatedUtc) VALUES ('b1', 'resolves', 'p-open', 'agent', '2020');
            INSERT INTO Hypotheses (HypothesisId, Seq, Statement, Mechanism, ChangeText, CreatedUtc, UpdatedUtc)
                VALUES ('h1', 1, 'vowels harmonise', 'rule', 'add a rule', '2020', '2020');
            INSERT INTO HypothesisProposals (HypothesisId, ProposalId, LinkedUtc) VALUES ('h1', 'p-open', '2020');
            INSERT INTO HypothesisTests (HypothesisId, TestNumber, Verdict, PredictedForms, RuleHits, ControlHitsJson, Margin, RecordedUtc)
                VALUES ('h1', 1, 'PASS', 3, 3, '[]', 2, '2020');
            INSERT INTO CorpusWordOpinions (FormKey, Signature, Agent, ProposalId, Form, Source, Decision, ReceiptId, RecordedUtc)
                VALUES ('k', 'sig', 'person', 'p-applied', 'kitabu', 'answer', 'approve', 'r1', '2020');
            INSERT INTO ReviewMarks (ProposalId, EntryKey, ContentDigest, EvidenceDigest, LookedAtUtc) VALUES ('p-open', 'e1', 'c', 'v', '2020');
            INSERT INTO WordTypeDispositions (FormKey, Form, Category, Evidence, RecordedBy, RecordedUtc)
                VALUES ('k', 'Maria', 'name', 'a person', 'Ana', '2020');
            INSERT INTO Requests (RequestId, TargetKind, TargetId, TargetLabel, CreatedUtc) VALUES ('req-1', 'word', 'w', 'kitabu', '2020');
            INSERT INTO StoreRelocations (OldFwDataPath, NewFwDataPath, RelocatedUtc, Basis) VALUES ('/old/p.fwdata', '/new/p.fwdata', '2020', 'name');
            INSERT INTO NamedSelections (SelectionName, TextIdsJson, AddedWordsJson, CreatedUtc, UpdatedUtc, TimeLimitMode, Revision)
                VALUES ('sel', '["t1"]', '["kitabu"]', '2020', '2020', 'Estimated', 1);
            INSERT INTO DefaultSelection (Id, SelectionName) VALUES (1, 'sel');
            INSERT INTO PhonologyExampleSets (SetId, Name, CurrentRevisionId) VALUES ('s1', 'set', 'rev1');
            INSERT INTO PhonologyExampleSetRevisions (RevisionId, SetId, RevisionNumber, ExecutableSha256, CitedRevisionSha256, ExampleCount, ProposalId, SavedUtc)
                VALUES ('rev1', 's1', 1, 'e', 'c', 1, 'p-open', '2020');
            INSERT INTO PhonologyExamples (RevisionId, Ordinal, ExampleId, Underlying, ExpectedJson, ContextJson)
                VALUES ('rev1', 0, 'x1', 'kitab', '[]', '{}');
            UPDATE MotifMetadata SET SetupSkippedUtc = '2020-06-01', CurrentAssessmentId = 'a-gone' WHERE Id = 1;
            """);
        Execute(db, MotifSchema.StoreIdentityDdl + "INSERT INTO MotifStoreIdentity (Id, StoreId) VALUES (1, 'store-id-from-the-old-store');");
    }

    public static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public static void Execute(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    public static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
