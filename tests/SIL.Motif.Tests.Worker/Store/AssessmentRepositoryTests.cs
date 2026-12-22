using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Store;

public sealed class AssessmentRepositoryTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = MachineScope.UniqueScratch("motif-assessments-");
    private readonly List<MotifDatabase> _databases = [];

    public AssessmentRepositoryTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void WordEvidenceIsCompressedAndRoundTrips()
    {
        var repository = NewRepository("compressed-word.fwdata", out var database);
        using var ownedDatabase = database;
        var word = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("same", true);
        repository.Record(NewAssessment("compressed", null, null, "Correctness", [word]));

        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT typeof(MorphologyJson), typeof(CorrectnessJson) FROM AssessedWords WHERE AssessmentId = 'compressed';";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("blob", reader.GetString(0));
        Assert.Equal("blob", reader.GetString(1));
        var restored = Assert.Single(repository.Get("compressed").Words!);
        Assert.Equal(
            JsonSerializer.Serialize(word.Morphology! with { ElapsedMs = 0, Index = 0 }),
            JsonSerializer.Serialize(restored.Morphology));
        Assert.True(restored.Morphology!.ElapsedMs >= 0);
        Assert.Equal(JsonSerializer.Serialize(word.Correctness), JsonSerializer.Serialize(restored.Correctness));
    }

    [Fact]
    public void IdenticalEvidenceIsSharedAcrossKindsAndDifferentEvidenceSurvives()
    {
        var repository = NewRepository("shared-words.fwdata", out var database);
        using var ownedDatabase = database;
        var word = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("same", true);
        var changed = word with { Morphology = word.Morphology! with { Capped = true } };
        repository.RecordBatch([
            NewAssessment("parse", null, null, "Coverage", [word]),
            NewAssessment("correct", null, null, "Correctness", [word]),
            NewAssessment("different", null, null, "Correctness", [changed]),
        ]);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(DISTINCT MorphologyJson) FROM AssessedWords;";
        Assert.Equal(2L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM AssessedWords;";
        Assert.Equal(2L, command.ExecuteScalar());
        Assert.Equal(JsonSerializer.Serialize(repository.Get("parse").Words),
            JsonSerializer.Serialize(repository.Get("correct").Words));
        Assert.False(Assert.Single(repository.Get("parse").Words!).Morphology!.Capped);
        Assert.True(Assert.Single(repository.Get("different").Words!).Morphology!.Capped);
    }

    [Fact]
    public void PruningSharedWordSetOwnerPreservesTheSurvivingAssessment()
    {
        var repository = NewRepository("shared-owner.fwdata", out var database);
        using var owned = database;
        var word = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("same", true);
        var old = NewAssessment("old-owner", null, null, "Coverage", [word],
            DateTimeOffset.UtcNow.AddDays(-100).ToString("O"));
        var current = NewAssessment("survivor", null, null, "Correctness", [word],
            DateTimeOffset.UtcNow.ToString("O"));
        repository.RecordBatch([old, current]);
        var expected = JsonSerializer.Serialize(repository.Get("survivor").Words);
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(1, AssessmentRetention.SweepStandalone(connection, transaction, lease, 0, ["survivor"]));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("old-owner"));
        Assert.Equal(expected, JsonSerializer.Serialize(repository.Get("survivor").Words));
        Assert.Equal("1", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords"));
    }

    [Fact]
    public void SharedWordSetsPreserveComparisonAndHistoricalReads()
    {
        var shared = NewRepository("shared-comparison.fwdata", out var sharedDatabase);
        var separate = NewRepository("separate-comparison.fwdata", out var separateDatabase);
        using var ownedShared = sharedDatabase;
        using var ownedSeparate = separateDatabase;
        var word = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("same", true);
        var changed = word with { Morphology = word.Morphology! with { Capped = true } };
        var records = new[]
        {
            NewAssessment("parse", null, null, "Coverage", [word], "2026-10-13T00:00:00Z"),
            NewAssessment("correct", null, null, "Correctness", [word], "2026-10-13T00:00:00Z"),
            NewAssessment("different", null, null, "Correctness", [changed], "2026-10-13T00:00:00Z"),
        };
        shared.RecordBatch(records);
        foreach (var record in records) separate.Record(record);

        Assert.Equal(JsonSerializer.Serialize(separate.ListBaselineAssessments("Correctness")),
            JsonSerializer.Serialize(shared.ListBaselineAssessments("Correctness")));
        var sharedComparison = AssessmentComparer.Compare(shared.Get("correct").ToComparable(),
            shared.Get("different").ToComparable());
        var separateComparison = AssessmentComparer.Compare(separate.Get("correct").ToComparable(),
            separate.Get("different").ToComparable());
        Assert.Equal(JsonSerializer.Serialize(separateComparison), JsonSerializer.Serialize(sharedComparison));
    }

    [Fact]
    public void StandaloneSweepRemovesSupersededAssessmentsWhileKeepingPinnedCurrentAndProposalRows()
    {
        var repository = NewRepository("closed-retention.fwdata", out var database);
        using var owned = database;
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        Execute(database, "UPDATE Proposals SET Status = 'applied' WHERE ProposalId = $proposal;", proposal.Value);
        for (var i = 0; i < 4; i++)
            repository.Record(NewAssessment("standalone-" + i, null, null, "Coverage",
                savedUtc: DateTimeOffset.UtcNow.AddMinutes(i - 10).ToString("O")));
        repository.Record(NewAssessment("proposal-row", proposal, "sha256:intent", "Correctness",
            savedUtc: DateTimeOffset.UtcNow.AddDays(-100).ToString("O")));
        Execute(database, "INSERT INTO AssessmentPins VALUES ('standalone-0', 'test', '2026-01-01T00:00:00Z');", proposal.Value);
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(2, AssessmentRetention.SweepStandalone(connection, transaction, lease,
                AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Equal("standalone-0", repository.Get("standalone-0").AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => repository.Get("standalone-1"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("standalone-2"));
        Assert.Equal("standalone-3", repository.Get("standalone-3").AssessmentId);
        Assert.Equal("proposal-row", repository.Get("proposal-row").AssessmentId);
        Assert.Equal("1", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM Proposals"));
    }

    [Fact]
    public void AttemptsAndParserWorkSurviveReadBackAndAMissingWorkStaysNull()
    {
        var repository = NewRepository("parser work.fwdata", out var database);
        using var ownedDatabase = database;
        repository.Record(NewAssessment("parser work", null, null, "Coverage",
        [
            new AssessedWord("bo", "capped", []) { Attempts = 200_000, ParserWork = 20_000_000_000L, IsIncomplete = true },
            new AssessedWord("za", "analysed", []) { Attempts = 12 },
        ]));

        var rows = repository.Get("parser work").Words!;

        Assert.Equal((200_000, 20_000_000_000L), (rows[0].Attempts, rows[0].ParserWork));
        Assert.Equal((12, (long?)null), (rows[1].Attempts, rows[1].ParserWork));
    }

    [Fact]
    public void SharedMorphologyAndApprovedExpectationsSurviveReadBackWithBothLimitFlags()
    {
        var repository = NewRepository("morphology.fwdata", out var database);
        using var ownedDatabase = database;
        var complete = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("same", true);
        var partial = complete with { Outcome = "timed-out", Morphology = complete.Morphology! with { Capped = true, TimedOut = true } };
        partial = partial with { Correctness = MorphologyCorrectness.Compare(partial.Morphology!, complete.Correctness!.Expectations) };
        repository.Record(NewAssessment("morphology", null, null, "Correctness", [partial, complete]));
        var rows = repository.Get("morphology").Words!;
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].Morphology!.Capped);
        Assert.True(rows[0].Morphology!.TimedOut);
        Assert.Equal("incomplete", rows[0].Correctness!.Status);
        Assert.Equal(1, rows[0].Correctness!.Matched);
        Assert.Equal(complete.Morphology!.Analyses[0].Morphs[0], rows[0].Morphology!.Analyses[0].Morphs[0]);
        Assert.Equal("covered", rows[1].Correctness!.Status);
        Assert.Single(rows[1].Correctness!.Expectations);
    }

    [Fact]
    public void ReadBackRejectsNoncontiguousStoredCaseOrdinals()
    {
        var repository = NewRepository("ordinals.fwdata", out var database);
        using var owned = database;
        repository.Record(NewAssessment("ordinal-test", null, null, "Correctness"));
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE AssessedWords SET OrdinalIndex = OrdinalIndex + 5 WHERE AssessmentId = 'ordinal-test'";
        command.ExecuteNonQuery();

        Assert.Throws<InvalidDataException>(() => repository.Get("ordinal-test"));
    }

    [Fact]
    public void FindLatestBaselineAssessmentDoesNotReadUnmatchedHistory()
    {
        var repository = NewRepository("matching-baseline.fwdata", out var database);
        using var ownedDatabase = database;
        var selected = Selection.Create("selection-1", ["bo", "za"]);
        var matching = NewAssessment("matching", null, null, "Coverage",
            [new AssessedWord("bo", "analysed", []), new AssessedWord("za", "no-analysis", [])],
            "2026-09-24T10:00:00.0000000+00:00") with { Subject = ((AssessmentSubject.Words)NewAssessment("matching", null, null, "Coverage",
            [new AssessedWord("bo", "analysed", []), new AssessedWord("za", "no-analysis", [])],
            "2026-09-24T10:00:00.0000000+00:00").Subject) with { Selection = selected } };
        var unrelated = NewAssessment("unrelated", null, null, "Coverage",
            [new AssessedWord("bo", "analysed", []), new AssessedWord("za", "no-analysis", [])],
            "2026-09-24T11:00:00.0000000+00:00") with { BaselineToken = "{\"baseline\":false}" };
        repository.RecordBatch([matching, unrelated]);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE AssessedWords SET OrdinalIndex = OrdinalIndex + 5 " +
                "WHERE AssessmentId = 'unrelated';";
            command.ExecuteNonQuery();
        }

        var result = repository.FindLatestBaselineAssessment(
            matching.Kind, matching.BaselineToken, selected.Sha256, selected.Words);

        Assert.NotNull(result);
        Assert.Equal("matching", result.AssessmentId);
        Assert.Equal(["bo", "za"], result.Words!.Select(word => word.Word));
    }

    [Fact]
    public void ReadBaselineAssessmentWordsLoadsOnlyNamedAssessmentFormsWithoutTimings()
    {
        var repository = NewRepository("selected-assessment-words.fwdata", out var database);
        using var ownedDatabase = database;
        var selected = NewAssessment("selected", null, null, "Coverage",
            [new AssessedWord("bo", "analysed", []), new AssessedWord("za", "no-analysis", [])]);
        var unrelated = NewAssessment("unrelated", null, null, "Coverage",
            [new AssessedWord("bo", "analysed", []), new AssessedWord("za", "no-analysis", [])]);
        repository.RecordBatch([selected, unrelated]);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE AssessedWords SET OrdinalIndex = OrdinalIndex + 5 " +
                "WHERE AssessmentId = 'unrelated';";
            command.ExecuteNonQuery();
        }

        var result = repository.ReadBaselineAssessmentWords("Coverage", selected.BaselineToken,
            ["selected"], ["za"]);

        var assessment = Assert.Single(result);
        Assert.Equal("selected", assessment.AssessmentId);
        Assert.Equal(["za"], assessment.Words!.Select(word => word.Word));
    }

    [Fact]
    public void RecordsAnAssessmentWithWordsAndAnalysesAndReadsItBackById()
    {
        var repository = NewRepository("record.fwdata", out _);
        var assessment = NewAssessment("a1", proposalId: null, proposalIntentDigest: null, kind: "parse");

        repository.Record(assessment);
        var result = repository.Get("a1");

        Assert.Equal("a1", result.AssessmentId);
        Assert.Null(result.ProposalId);
        Assert.Null(result.ProposalIntentDigest);
        Assert.Equal("pangloss", result.Assessor);
        Assert.Equal("parse", result.Kind);
        Assert.Equal("{\"words\":\"all\"}", result.ScopeJson);
        Assert.Equal("sha256:scope", result.ScopeDigest);
        Assert.Equal("whitespace", result.TokeniserName);
        Assert.Equal("1", result.TokeniserVersion);
        Assert.Equal("{\"baseline\":true}", result.BaselineToken);
        Assert.NotNull(result.Words);
        Assert.Equal(2, result.Words!.Count);
        Assert.Equal("bo", result.Words[0].Word);
        Assert.Single(result.Words[0].Analyses);
        Assert.Equal("guid-root", result.Words[0].Analyses[0].MorphemeGuids[0]);
        Assert.Empty(result.Words[1].Analyses);
    }

    [Fact]
    public void GetReturnsEveryFieldWithWordAndAnalysisOrderIntact_WhichIsWhatAnalysesReadsBack()
    {
        var repository = NewRepository("round-trip.fwdata", out var database);
        using var _ = database;
        var words = new AssessedWord[]
        {
            new("mbali", "Analysed",
            [
                new ParsedAnalysis("cat-d1", ["m1", "m2"], 0, "d1"),
                new ParsedAnalysis("cat-d2", ["m3"], 0, "d2"),
            ]),
            new("nyumba", "NoAnalysis", []),
        };
        repository.Record(NewAssessment("assessment/round-trip", null, null, "Coverage", words));

        var stored = repository.Get("assessment/round-trip").ToStored();

        Assert.Equal("sha256:outcome", stored.Report.OutcomeDigest);
        Assert.Equal("sha256:grammar", stored.Report.GrammarSourceSha256);
        Assert.Equal("selection-1", stored.Selection.Name);
        Assert.Equal(["bo", "za"], stored.Selection.Words);
        Assert.Equal(2, stored.Report.Words.Count);
        Assert.Equal("mbali", stored.Report.Words[0].Word);
        // Order within a word's analyses, and morpheme order within an analysis, must both survive the store.
        Assert.Equal(["m1", "m2"], stored.Report.Words[0].Analyses[0].MorphemeGuids);
        Assert.Equal("d2", stored.Report.Words[0].Analyses[1].IdentityDigest);
        Assert.Equal("nyumba", stored.Report.Words[1].Word);
        Assert.Empty(stored.Report.Words[1].Analyses);
    }

    [Fact]
    public void ProjectStandingAndTextOccurrenceCountSurviveReadBack()
    {
        var repository = NewRepository("standing.fwdata", out var database);
        using var owned = database;
        var word = new AssessedWord("motifa", "analysed", [])
        {
            ProjectStanding = SIL.Motif.Contract.Responses.ProjectStanding.Approved,
            OccurrenceCount = 7,
        };

        repository.Record(NewAssessment("standing", null, null, "Coverage", [word]));

        var stored = Assert.Single(repository.Get("standing").Words!);
        Assert.Equal(SIL.Motif.Contract.Responses.ProjectStanding.Approved, stored.ProjectStanding);
        Assert.Equal(7, stored.OccurrenceCount);
    }

    [Fact]
    public void BatchSignaturesSurviveStorageWithoutChangingCompletionOrInventingAnalyses()
    {
        var repository = NewRepository("batch-signatures.fwdata", out var database);
        using var ownedDatabase = database;
        var batch = new BatchAnalysis(BatchTsvParser.Parse(
            "0\tpartial\t15\tCAP\troot+noun\n1\tcapped-empty\t16\tCAP\t-\n" +
            "2\ttimed\t1000\tTIMEOUT\troot+verb\n3\tfinished\t20\tok\troot+noun\n" +
            "4\tabsent\t21\tok\t-\n"), 1000, "grammar.fwdata", []);
        var words = AssessmentMaterial.From(new AssessmentRaw.Batch(batch));
        repository.Record(NewAssessment("batch-signatures", null, null, "Coverage", words));

        var stored = repository.Get("batch-signatures").Words!;
        Assert.Equal(new[] { "partial", "capped-empty", "timed", "finished", "absent" }, stored.Select(word => word.Word));
        Assert.Equal(new[] { "capped", "capped", "timed-out", "analysed", "no-analysis" }, stored.Select(word => word.Outcome));
        Assert.Equal(new[] { "root+noun", "-", "root+verb", "root+noun", "-" }, stored.Select(word => word.RawSignature));
        Assert.Equal(new int?[] { 15, 16, 1000, 20, 21 }, stored.Select(word => word.ElapsedMs));
        Assert.All(stored, word => Assert.Empty(word.Analyses));
    }

    [Fact]
    public void StandaloneSweepKeepsRecentPinnedCurrentTrialAndReplacementEvidence()
    {
        var repository = NewRepository("standalone-roots.fwdata", out var database);
        using var owned = database;
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var ids = new[] { "old", "pinned", "current", "trial", "root", "replacement", "newest" };
        for (var i = 0; i < ids.Length; i++)
            repository.Record(NewAssessment(ids[i], null, null, "Coverage", savedUtc: start.AddMinutes(i).ToString("O"))
                with { ReplacesAssessmentId = ids[i] == "replacement" ? "root" : null });
        Execute(database, "INSERT INTO AssessmentPins VALUES ('pinned', 'test', '2026-01-01T00:00:00Z');", "unused");
        new JobRepository(database).Create("job", "project", "trial", "{\"baselineAssessmentIds\":[\"trial\"]}",
            "2026-01-01T00:00:00Z");
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var removed = AssessmentRetention.SweepStandalone(connection, transaction, lease, 2, ["current"]);
        transaction.Commit();

        Assert.Equal(1, removed);
        Assert.Throws<KeyNotFoundException>(() => repository.Get("old"));
        foreach (var id in ids.Skip(1)) Assert.Equal(id, repository.Get(id).AssessmentId);
    }

    [Fact]
    public void PruneKeepsAnExistingReadSnapshotCompleteAndExpiredInputsAreRefused()
    {
        var repository = NewRepository("standalone-snapshot.fwdata", out var database);
        using var owned = database;
        repository.Record(NewAssessment("old", null, null, "Coverage", savedUtc: DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")));
        repository.Record(NewAssessment("new", null, null, "Coverage", savedUtc: DateTimeOffset.UtcNow.ToString("O")));
        using var readerConnection = database.OpenConnection();
        using var readerTransaction = readerConnection.BeginTransaction(deferred: true);
        var typed = (AssessmentRepository)repository;
        Assert.Equal(2, typed.Get(readerConnection, readerTransaction, "old").Words!.Count);
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var writer = database.OpenConnection())
        using (var transaction = writer.BeginTransaction())
        {
            Assert.Equal(1, AssessmentRetention.SweepStandalone(writer, transaction, lease, 1, []));
            transaction.Commit();
        }
        Assert.Equal(2, typed.Get(readerConnection, readerTransaction, "old").Words!.Count);
        readerTransaction.Dispose();
        Assert.Throws<AssessmentExpiredException>(() => repository.ReadBaselineAssessmentWords(
            "Coverage", "{\"baseline\":true}", ["old"], ["bo"]));
        Assert.Throws<AssessmentExpiredException>(() => new JobRepository(database).CreateTrial("late", "project",
            "{}", "2026-01-03T00:00:00Z", ["old"], CanonicalId.Mint("proposal/"), null));
        Assert.Null(new JobRepository(database).Get("late"));
    }

    [Fact]
    public void StandaloneSweepRequiresTheMatchingLeaseAndRollsBackOnFailure()
    {
        var repository = NewRepository("standalone-rollback.fwdata", out var database);
        using var owned = database;
        _ = NewRepository("other-lease.fwdata", out var other);
        using var otherOwned = other;
        repository.Record(NewAssessment("old", null, null, "Coverage", savedUtc: DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")));
        repository.Record(NewAssessment("new", null, null, "Coverage", savedUtc: DateTimeOffset.UtcNow.ToString("O")));
        using var otherLease = ProjectParseLease.TryAcquire(other)!;
        using var connection = database.OpenConnection();
        using (var transaction = connection.BeginTransaction())
            Assert.Throws<InvalidOperationException>(() => AssessmentRetention.SweepStandalone(
                connection, transaction, otherLease, 1, []));
        Execute(database, "CREATE TRIGGER FailStandaloneSweep BEFORE DELETE ON Assessments " +
            "BEGIN SELECT RAISE(ABORT, 'forced failure'); END;", "unused");
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var transaction = connection.BeginTransaction())
            Assert.Throws<SqliteException>(() => AssessmentRetention.SweepStandalone(connection, transaction, lease, 1, []));
        Assert.Equal(2, repository.Get("old").Words!.Count);
        Assert.Equal(2, repository.Get("new").Words!.Count);
    }

    [Fact]
    public void MissingRawSignaturesRemainAbsentAlongsideAuthoritativeAnalyses()
    {
        var repository = NewRepository("absent-signature.fwdata", out var database);
        using var ownedDatabase = database;
        repository.Record(NewAssessment("absent-signature", null, null, "Correctness"));

        var words = repository.Get("absent-signature").Words!;
        Assert.All(words, word => Assert.Null(word.RawSignature));
        Assert.Single(words[0].Analyses);
    }

    [Fact]
    public void SharedInvocationEvidenceRoundTripsOnceWithAbsentParserMetadata()
    {
        var repository = NewRepository("invocation.fwdata", out var database);
        using var ownedDatabase = database;
        var evidence = Invocation("shared-run");
        var first = NewAssessment("timing", null, null, "Coverage") with
        { OutcomeDigest = null,
                SemanticDigest = null,
                ModelFingerprint = null,
                Pipeline = null,
                DiagnosticCount = null,
                Material = NewAssessment("timing", null, null, "Coverage").RequireWordMaterial() with { Invocation = evidence } };
        repository.RecordBatch([first, first with { AssessmentId = "stats", Kind = "Correctness" }]);

        var stored = repository.Get("timing");
        Assert.Equal(evidence, stored.Invocation);
        Assert.Equal(evidence, repository.Get("stats").Invocation);
        Assert.Null(stored.OutcomeDigest);
        Assert.Null(stored.SemanticDigest);
        Assert.Null(stored.ModelFingerprint);
        Assert.Null(stored.Pipeline);
        Assert.Null(stored.DiagnosticCount);
        Assert.Throws<InvalidOperationException>(() => stored.ToStored());
        using var connection = database.OpenConnection();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM AssessmentInvocations;";
        Assert.Equal(1L, count.ExecuteScalar());
    }

    [Fact]
    public void ACollisionOnTheSecondBatchRowRollsBackTheFirstRowAndInvocation()
    {
        var repository = NewRepository("atomic-batch.fwdata", out var database);
        using var ownedDatabase = database;
        var first = NewAssessment("duplicate", null, null, "Coverage") with { Material = NewAssessment("duplicate", null, null, "Coverage").RequireWordMaterial() with { Invocation = Invocation("rollback-run") } };
        Assert.Throws<SqliteException>(() => repository.RecordBatch([first, first]));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("duplicate"));
        using var connection = database.OpenConnection();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM AssessmentInvocations;";
        Assert.Equal(0L, count.ExecuteScalar());
    }

    [Fact]
    public void AnInvocationIdCannotBeReusedForDifferentEvidence()
    {
        var repository = NewRepository("conflicting-evidence.fwdata", out var database);
        using var ownedDatabase = database;
        var first = NewAssessment("original", null, null, "Coverage") with { Material = NewAssessment("original", null, null, "Coverage").RequireWordMaterial() with { Invocation = Invocation("same-run") } };
        repository.Record(first);
        var conflicting = first with
        { AssessmentId = "conflicting",
                Material = first.RequireWordMaterial() with { Invocation = first.Invocation! with { PerWordParserWorkLimit = 7 } } };
        Assert.Throws<InvalidOperationException>(() => repository.RecordBatch([conflicting]));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("conflicting"));
        Assert.Equal(first.Invocation, repository.Get("original").Invocation);
    }

    [Fact]
    public void GrammarFindingsSurviveTheInvocationSharedByEveryKindOfOneRun()
    {
        var repository = NewRepository("findings.fwdata", out var database);
        using var ownedDatabase = database;
        var evidence = Invocation("findings-run") with
        {
            GrammarWarnings = string.Join('\n',
                "warning: no boundary marker representation '+' found",
                "warning: allomorph \"a3547f67\": cannot segment \"d+\"; skipped"),
        };
        var first = NewAssessment("timing", null, null, "Coverage") with
        { OutcomeDigest = null,
                SemanticDigest = null,
                ModelFingerprint = null,
                Pipeline = null,
                DiagnosticCount = null,
                Material = NewAssessment("timing", null, null, "Coverage").RequireWordMaterial() with { Invocation = evidence } };

        repository.RecordBatch([first, first with { AssessmentId = "stats", Kind = "Correctness" }]);

        var stored = repository.Get("timing").Invocation!;
        Assert.Equal(evidence, stored);
        Assert.Equal(evidence, repository.Get("stats").Invocation);
        Assert.Equal(2, stored.GrammarWarningLines.Count);
        Assert.Equal("warning: no boundary marker representation '+' found", stored.GrammarWarningLines[0]);
        Assert.Contains("cannot segment", stored.GrammarWarningLines[1]);
    }

    [Fact]
    public void AnInvocationThatReportedNothingReadsBackAsNoFindingsRatherThanOneBlankOne()
    {
        var repository = NewRepository("quiet.fwdata", out var database);
        using var ownedDatabase = database;
        repository.Record(NewAssessment("quiet", null, null, "Coverage") with
        { OutcomeDigest = null,
                SemanticDigest = null,
                ModelFingerprint = null,
                Pipeline = null,
                DiagnosticCount = null,
                Material = NewAssessment("quiet", null, null, "Coverage").RequireWordMaterial() with { Invocation = Invocation("quiet-run") } });

        var stored = repository.Get("quiet").Invocation!;

        Assert.Null(stored.GrammarWarnings);
        Assert.Empty(stored.GrammarWarningLines);
    }

    private static BatchInvocationEvidence Invocation(string id) => new(
        id, "source.fwdata", "sha256:source", "sha256:executable", "words.txt", "sha256:words",
        "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 1000, 200000, 1);

    [Fact]
    public void MaterialCopiesInvocationEvidenceWithoutFillingMissingParserMetadata()
    {
        var evidence = Invocation("material-run");
        var produced = new ProducedAssessment(AssessmentKind.Coverage, "sha256:source",
            null, null, null, null, null, new AssessmentRaw.WordMeasurements([])) { Invocation = evidence };
        var record = AssessmentMaterial.ToWordRecord(produced, "material", null, null, "pangloss", "{}",
            "sha256:scope", "baseline", new AssessmentSubject.Words(Selection.Create("selection", []), "whitespace", "1"));
        Assert.Equal(evidence, record.Invocation);
        Assert.Null(record.OutcomeDigest);
        Assert.Null(record.SemanticDigest);
        Assert.Null(record.ModelFingerprint);
        Assert.Null(record.Pipeline);
        Assert.Null(record.DiagnosticCount);
    }

    [Fact]
    public void GetThrowsForAnUnrecordedAssessment()
    {
        var repository = NewRepository("missing.fwdata", out _);
        Assert.Throws<KeyNotFoundException>(() => repository.Get("nope"));
    }

    [Fact]
    public void ListsByProposalAndByKind()
    {
        var repository = NewRepository("lists.fwdata", out var database);
        var proposal1 = CanonicalId.Mint("proposal/");
        var proposal2 = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal1.Value);
        SeedProposal(database, proposal2.Value);

        repository.Record(NewAssessment("parse-1", proposal1, "sha256:intent1", "parse"));
        repository.Record(NewAssessment("parse-2", proposal2, "sha256:intent2", "parse"));
        repository.Record(NewAssessment("size-1", proposal1, "sha256:intent1", "engine-size"));

        var byProposal = repository.ListByProposal(proposal1);
        Assert.Equal(2, byProposal.Count);
        Assert.All(byProposal, record => Assert.Equal(proposal1, record.ProposalId));
        Assert.All(byProposal, record => Assert.Null(record.Words));

        var byKind = repository.ListByKind("parse");
        Assert.Equal(2, byKind.Count);
        Assert.All(byKind, record => Assert.Equal("parse", record.Kind));
        Assert.Empty(repository.ListByKind("difference"));
    }

    [Fact]
    public void ListBaselineAssessmentsReturnsOnlyProposalFreeRowsOfOneKindWithWordsPopulated_NewestLast()
    {
        var repository = NewRepository("baseline-runs.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);

        repository.Record(NewAssessment("baseline-older", null, null, "Coverage", savedUtc: "2020-01-01T00:00:00Z"));
        repository.Record(NewAssessment("baseline-newest", null, null, "Coverage", savedUtc: "2020-01-02T00:00:00Z"));
        repository.Record(NewAssessment("trial-run", proposal, "sha256:intent", "Coverage"));
        repository.Record(NewAssessment("baseline-other-kind", null, null, "engine-size"));

        var runs = repository.ListBaselineAssessments("Coverage");

        Assert.Equal(["baseline-older", "baseline-newest"], runs.Select(r => r.AssessmentId).ToArray());
        Assert.All(runs, run => Assert.Null(run.ProposalId));
        Assert.All(runs, run => Assert.NotNull(run.Words));
        Assert.Equal("bo", runs[^1].Words![0].Word);
    }

    [Fact]
    public void PromotionMovesThePointerAndReadingCurrentReturnsWhatWasPromoted()
    {
        var repository = NewRepository("promote.fwdata", out _);
        Assert.Null(repository.GetCurrent());
        repository.Record(NewAssessment("candidate-1", null, null, "parse"));
        repository.Record(NewAssessment("candidate-2", null, null, "parse"));

        repository.PromoteToCurrent("candidate-1");
        Assert.Equal("candidate-1", repository.GetCurrent()!.AssessmentId);

        repository.PromoteToCurrent("candidate-2");
        Assert.Equal("candidate-2", repository.GetCurrent()!.AssessmentId);
    }

    [Fact]
    public void PromoteToCurrentThrowsForAnUnrecordedAssessment()
    {
        var repository = NewRepository("promote-missing.fwdata", out _);
        Assert.Throws<KeyNotFoundException>(() => repository.PromoteToCurrent("nope"));
    }

    [Fact]
    public void RecordRollsBackEverythingOnAGenuinePrimaryKeyCollision()
    {
        var repository = NewRepository("atomic.fwdata", out var database);
        var original = NewAssessment("collide", null, null, "parse");
        repository.Record(original);

        var colliding = NewAssessment("collide", null, null, "parse", words:
        [
            new AssessedWord("different-word", "complete", [])
        ]);

        Assert.ThrowsAny<SqliteException>(() => repository.Record(colliding));

        // The original row survives untouched, and none of the second attempt's words landed anywhere.
        using var connection = database.OpenConnection();
        using (var assessmentCount = connection.CreateCommand())
        {
            assessmentCount.CommandText = "SELECT COUNT(*) FROM Assessments WHERE AssessmentId = 'collide';";
            Assert.Equal(1L, assessmentCount.ExecuteScalar());
        }
        using (var wordCount = connection.CreateCommand())
        {
            wordCount.CommandText = "SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId = 'collide';";
            Assert.Equal(2L, wordCount.ExecuteScalar());
        }
        using (var differentWord = connection.CreateCommand())
        {
            differentWord.CommandText = "SELECT COUNT(*) FROM AssessedWords WHERE Word = 'different-word';";
            Assert.Equal(0L, differentWord.ExecuteScalar());
        }
        var reread = repository.Get("collide");
        Assert.Equal(2, reread.Words!.Count);
        Assert.Equal("bo", reread.Words[0].Word);
    }

    /// <summary>
    /// The trap ADR 0020's Trial amendment names: promotion must happen before the sweep, and the promoted
    /// Assessment must survive by identity, not by hoping the sweep never learns to run first.
    /// </summary>
    [Fact]
    public void SweepDeletesTheProposalsOtherAssessments_ButThePromotedOneSurvivesByIdentity()
    {
        var repository = NewRepository("sweep-trap.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);

        repository.Record(NewAssessment("promoted", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("scratch-1", proposal, "sha256:intent", "Coverage"));
        repository.Record(NewAssessment("scratch-2", proposal, "sha256:older-intent", "Correctness"));

        // Promotion happens first, exactly as apply must sequence it.
        repository.PromoteToCurrent("promoted");
        repository.DeleteByProposal(proposal, exceptAssessmentId: "promoted");

        // Asserted after the sweep has already run — the identity exclusion, not the ordering, is what is pinned.
        Assert.Equal("promoted", repository.Get("promoted").AssessmentId);
        Assert.Equal("promoted", repository.GetCurrent()!.AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => repository.Get("scratch-1"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("scratch-2"));
        Assert.DoesNotContain(repository.ListByProposal(proposal), record => record.AssessmentId != "promoted");
    }

    [Fact]
    public void SweepWithNoExceptionDeletesEveryAssessmentOnTheProposal()
    {
        var repository = NewRepository("sweep-all.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("only-one", proposal, "sha256:intent", "Correctness"));

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        Assert.Empty(repository.ListByProposal(proposal));
    }

    [Fact]
    public void SweepReclaimsOrphanedPayloadsButKeepsSharedPayloads()
    {
        var repository = NewRepository("sweep-payloads.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        var shared = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("shared", true);
        var removed = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("removed", true);
        repository.Record(NewAssessment("removed", proposal, "sha256:intent", "Correctness", [shared, removed]));
        repository.Record(NewAssessment("kept", null, null, "Correctness", [shared]));
        var before = int.Parse(Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessmentWordPayloads;"));

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        var after = int.Parse(Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessmentWordPayloads;"));
        Assert.True(after > 0 && after < before);
        Assert.Equal("shared", Assert.Single(repository.Get("kept").Words!).Morphology!.Word);
    }

    [Fact]
    public void MissingReferencedWordPayloadIsNotReadAsEmptyEvidence()
    {
        var repository = NewRepository("missing-payload.fwdata", out var database);
        var word = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("word", true);
        repository.Record(NewAssessment("assessment", null, null, "Correctness", [word]));
        using (var connection = database.OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = OFF; DELETE FROM AssessmentWordPayloads;";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => repository.Get("assessment"));
    }

    [Fact]
    public void SweepLeavesAnotherProposalsAssessmentsUntouched()
    {
        var repository = NewRepository("sweep-other.fwdata", out var database);
        var swept = CanonicalId.Mint("proposal/");
        var untouched = CanonicalId.Mint("proposal/");
        SeedProposal(database, swept.Value);
        SeedProposal(database, untouched.Value);
        repository.Record(NewAssessment("swept-1", swept, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("kept-1", untouched, "sha256:intent", "Correctness"));

        repository.DeleteByProposal(swept, exceptAssessmentId: null);

        Assert.Empty(repository.ListByProposal(swept));
        Assert.Equal("kept-1", repository.Get("kept-1").AssessmentId);
    }

    [Fact]
    public void SweepKeepsAnAssessmentAReportCitesAndTheReportsBinding()
    {
        var repository = NewRepository("sweep-report.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("reported", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("loose", proposal, "sha256:intent", "Coverage"));
        Execute(database, "INSERT INTO Reports (ReportId, ProposalId, AssessmentId, ReportJson, CreatedUtc) " +
            "VALUES ('report/1', $proposal, 'reported', '{}', '2026-10-13T00:00:00Z');", proposal.Value);

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        Assert.Equal("reported", repository.Get("reported").AssessmentId);
        Assert.Equal("reported", Scalar(database, "SELECT AssessmentId FROM Reports WHERE ReportId = 'report/1';"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("loose"));
    }

    [Fact]
    public void SweepRemovesTheAssessmentsASavedDifferenceCitesBecauseItCarriesWhatItNeedsByValue()
    {
        var repository = NewRepository("sweep-difference.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("before", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("root", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("middle", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("after", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("uncited", proposal, "sha256:intent", "Coverage"));
        Execute(database, "UPDATE Assessments SET ReplacesAssessmentId = 'root' WHERE AssessmentId = 'middle';", proposal.Value);
        Execute(database, "UPDATE Assessments SET ReplacesAssessmentId = 'middle' WHERE AssessmentId = 'after';", proposal.Value);

        var differences = new ProposalDifferenceRepository(database);
        differences.Publish(new NewProposalDifference(
            DifferenceSummary("difference/1", proposal.Value, "before", "after"), []));

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        foreach (var id in new[] { "before", "root", "middle", "after", "uncited" })
            Assert.Throws<KeyNotFoundException>(() => repository.Get(id));
        Assert.Equal(("before", "after"),
            (differences.GetSummary("difference/1")!.BeforeAssessmentId,
                differences.GetSummary("difference/1")!.AfterAssessmentId));
    }

    [Fact]
    public void SweepKeepsAssessmentIdsInEveryFrozenParsimonyCitationSlot()
    {
        var repository = NewRepository("sweep-parsimony.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("report/top-level", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("report/inputs", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("report/evidence", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("report/uncited", proposal, "sha256:intent", "Coverage"));
        new ReportRepository(database).Save(ParsimonyReport(
            "report/parsimony", ["report/top-level"], ["report/inputs"], ["report/evidence"]));

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        Assert.Equal("report/top-level", repository.Get("report/top-level").AssessmentId);
        Assert.Equal("report/inputs", repository.Get("report/inputs").AssessmentId);
        Assert.Equal("report/evidence", repository.Get("report/evidence").AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => repository.Get("report/uncited"));
    }

    [Fact]
    public void SweepAcceptsAnOmittedOptionalParsimonyAssessmentIdsList()
    {
        var repository = NewRepository("sweep-parsimony-optional-assessment-ids.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("report/uncited", proposal, "sha256:intent", "Correctness"));
        var report = ParsimonyReport("report/optional-assessment-ids", [], [], []);
        var reportJson = JsonNode.Parse(report.ReportJson)!.AsObject();
        Assert.True(reportJson.Remove("assessmentIds"));
        var omittedListReport = report with
        {
            ReportJson = reportJson.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
        var read = JsonSerializer.Deserialize<ParsimonyReportResponse>(omittedListReport.ReportJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(read);
        Assert.Empty(read.AssessmentIds);
        Assert.Empty(read.Inputs.AssessmentIds);
        Assert.NotNull(read.JoinQuality);
        new ReportRepository(database).Save(omittedListReport);

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        Assert.Throws<KeyNotFoundException>(() => repository.Get("report/uncited"));
    }

    [Fact]
    public void SweepRefusesAnExplicitNullOptionalParsimonyAssessmentIdsList()
    {
        var repository = NewRepository("sweep-parsimony-null-assessment-ids.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("report/unknown", proposal, "sha256:intent", "Correctness"));
        var report = ParsimonyReport("report/null-assessment-ids", [], [], []);
        var reportJson = JsonNode.Parse(report.ReportJson)!.AsObject();
        reportJson["assessmentIds"] = null;
        new ReportRepository(database).Save(report with
        {
            ReportJson = reportJson.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        });

        Assert.Throws<InvalidDataException>(() => repository.DeleteByProposal(proposal, exceptAssessmentId: null));

        Assert.Equal("report/unknown", repository.Get("report/unknown").AssessmentId);
    }

    [Fact]
    public void SweepRefusesMalformedFrozenParsimonyCitationsWithoutDeletingAssessments()
    {
        var repository = NewRepository("sweep-parsimony-malformed.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("cited-or-unknown", proposal, "sha256:intent", "Correctness"));
        new ReportRepository(database).Save(new ReportRecord(
            "report/malformed", null, null, "{}", "{}", "parsimony"));

        Assert.Throws<InvalidDataException>(() => repository.DeleteByProposal(proposal, exceptAssessmentId: null));

        Assert.Equal("cited-or-unknown", repository.Get("cited-or-unknown").AssessmentId);
    }

    [Fact]
    public void SweepRefusesAnUnknownFrozenParsimonyCitationFieldWithoutDeletingAssessments()
    {
        var repository = NewRepository("sweep-parsimony-unknown-field.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("cited-or-unknown", proposal, "sha256:intent", "Correctness"));
        var report = ParsimonyReport("report/unknown-field", ["cited-or-unknown"], ["cited-or-unknown"],
            ["cited-or-unknown"]);
        var reportJson = report.ReportJson[..^1] + ",\"futureReferences\":[\"cited-or-unknown\"]}";
        new ReportRepository(database).Save(report with { ReportJson = reportJson });

        Assert.Throws<InvalidDataException>(() => repository.DeleteByProposal(proposal, exceptAssessmentId: null));

        Assert.Equal("cited-or-unknown", repository.Get("cited-or-unknown").AssessmentId);
    }

    [Fact]
    public void SweepRefusesAnUnrecognizedReportKindWithoutDeletingAssessments()
    {
        var repository = NewRepository("sweep-unknown-report.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("cited-or-unknown", proposal, "sha256:intent", "Correctness"));
        new ReportRepository(database).Save(new ReportRecord(
            "report/unknown", null, null, "{\"assessmentIds\":[\"cited-or-unknown\"]}", "{}", "future-report"));

        Assert.Throws<InvalidDataException>(() => repository.DeleteByProposal(proposal, exceptAssessmentId: null));

        Assert.Equal("cited-or-unknown", repository.Get("cited-or-unknown").AssessmentId);
    }

    [Fact]
    public void SweepKeepsAPinnedAssessment()
    {
        var repository = NewRepository("sweep-pinned.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("pinned", proposal, "sha256:intent", "Correctness"));
        Execute(database, "INSERT INTO AssessmentPins (AssessmentId, PinnedBy, PinnedUtc) " +
            "VALUES ('pinned', 'linguist', '2026-10-13T00:00:00Z');", proposal.Value);

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        Assert.Equal("pinned", repository.Get("pinned").AssessmentId);
    }

    [Fact]
    public void SweepKeepsARetainedMemberAndTakesALooseNeighbour()
    {
        var repository = NewRepository("sweep-retained.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("retained", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("loose", proposal, "sha256:intent", "Coverage"));
        // Membership is what the sweep reads; the aggregate's own rows are not needed to show it is honoured.
        Execute(database, "PRAGMA foreign_keys = OFF; INSERT INTO RetainedInvocationMembers (InvocationId, Kind, " +
            "AssessmentId) VALUES ('invocation/1', 'Correctness', 'retained'); PRAGMA foreign_keys = ON;", proposal.Value);

        repository.DeleteByProposal(proposal, exceptAssessmentId: null);

        Assert.Equal("retained", repository.Get("retained").AssessmentId);
        Assert.Equal("retained", Scalar(database, "SELECT AssessmentId FROM RetainedInvocationMembers;"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("loose"));
    }

    [Fact]
    public void SweepKeepsEveryRootASurvivingReplacementNeedsWithItsLineageUnchanged()
    {
        var repository = NewRepository("sweep-replaced.fwdata", out var database);
        var swept = CanonicalId.Mint("proposal/");
        var other = CanonicalId.Mint("proposal/");
        SeedProposal(database, swept.Value);
        SeedProposal(database, other.Value);
        repository.Record(NewAssessment("root", swept, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("middle", swept, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("survivor", other, "sha256:intent", "Correctness"));
        Execute(database, "UPDATE Assessments SET ReplacesAssessmentId = 'root' WHERE AssessmentId = 'middle';", swept.Value);
        Execute(database, "UPDATE Assessments SET ReplacesAssessmentId = 'middle' WHERE AssessmentId = 'survivor';", swept.Value);
        var before = Scalar(database, "SELECT group_concat(AssessmentId || '>' || IFNULL(ReplacesAssessmentId, '-'), ',') " +
            "FROM (SELECT * FROM Assessments ORDER BY AssessmentId);");

        repository.DeleteByProposal(swept, exceptAssessmentId: null);

        Assert.Equal(before, Scalar(database, "SELECT group_concat(AssessmentId || '>' || IFNULL(ReplacesAssessmentId, '-'), ',') " +
            "FROM (SELECT * FROM Assessments ORDER BY AssessmentId);"));
    }

    [Fact]
    public void ASweepThatFailsLateLeavesEveryRowItHadTouched()
    {
        var repository = NewRepository("sweep-rollback.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        repository.Record(NewAssessment("first", proposal, "sha256:intent", "Correctness"));
        repository.Record(NewAssessment("second", proposal, "sha256:intent", "Coverage"));
        repository.Record(NewAssessment("uncited", proposal, "sha256:intent", "Coverage"));
        var differences = new ProposalDifferenceRepository(database);
        differences.Publish(new NewProposalDifference(
            DifferenceSummary("difference/rollback", proposal.Value, "first", "second"), []));
        var words = Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords;");
        Execute(database, "CREATE TRIGGER FailLateSweep BEFORE DELETE ON Assessments " +
            "BEGIN SELECT RAISE(ABORT, 'injected late failure'); END;", proposal.Value);

        Assert.ThrowsAny<SqliteException>(() => repository.DeleteByProposal(proposal, exceptAssessmentId: null));

        Assert.Equal("first", repository.Get("first").AssessmentId);
        Assert.Equal("second", repository.Get("second").AssessmentId);
        Assert.Equal("uncited", repository.Get("uncited").AssessmentId);
        Assert.Equal(("first", "second"),
            (differences.GetSummary("difference/rollback")!.BeforeAssessmentId,
                differences.GetSummary("difference/rollback")!.AfterAssessmentId));
        Assert.Equal(words, Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords;"));
    }

    [Fact]
    public void DeletingAProposalWithAPinnedTrialLeavesCurrentEvidenceOnTheRealBaseline()
    {
        var repository = NewRepository("delete-pinned.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        Execute(database, "UPDATE Proposals SET Status = 'rejected' WHERE ProposalId = $proposal;", proposal.Value);
        repository.Record(NewAssessment("baseline", null, null, "Coverage", savedUtc: "2026-10-13T00:00:00Z"));
        repository.Record(NewAssessment("trial", proposal, "sha256:intent", "Coverage", savedUtc: "2026-10-13T01:00:00Z"));
        Execute(database, "INSERT INTO AssessmentPins (AssessmentId, PinnedBy, PinnedUtc) " +
            "VALUES ('trial', 'linguist', '2026-10-13T00:00:00Z');", proposal.Value);
        var selection = Selection.Create("selection-1", ["bo", "za"]);

        Assert.ThrowsAny<InvalidOperationException>(() => new ProposalRepository(database).DeleteArchived(proposal));

        Assert.Equal("baseline", repository.FindLatestBaselineAssessment(
            "Coverage", "{\"baseline\":true}", selection.Sha256, selection.Words)!.AssessmentId);
        Assert.Equal(proposal, repository.Get("trial").ProposalId);
    }

    [Fact]
    public void DeletingAClosedProposalTakesItsOwnReportsAndUnneededAssessmentsWithIt()
    {
        var repository = NewRepository("delete-closed.fwdata", out var database);
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);
        Execute(database, "UPDATE Proposals SET Status = 'rejected' WHERE ProposalId = $proposal;", proposal.Value);
        repository.Record(NewAssessment("reported", proposal, "sha256:intent", "Correctness"));
        Execute(database, "INSERT INTO Reports (ReportId, ProposalId, AssessmentId, ReportJson, CreatedUtc) " +
            "VALUES ('report/1', $proposal, 'reported', '{}', '2026-10-13T00:00:00Z');", proposal.Value);

        new ProposalRepository(database).DeleteArchived(proposal);

        Assert.Equal("0", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM Assessments;"));
        Assert.Equal("0", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM Reports;"));
        Assert.Equal("0", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM Proposals;"));
    }

    private static void Execute(MotifDatabase database, string sql, string proposalId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.ExecuteNonQuery();
    }

    private static ReportRecord ParsimonyReport(string reportId, IReadOnlyList<string> responseAssessmentIds,
        IReadOnlyList<string> inputAssessmentIds, IReadOnlyList<string> evidenceAssessmentIds)
    {
        var token = new BaselineToken("project", "sha256:" + new string('1', 64), "1",
            "2026-10-13T00:00:00Z", "sha256:" + new string('2', 64));
        var inputs = ParsimonyInputs(token, inputAssessmentIds);
        var response = new ParsimonyReportResponse(reportId, inputs, [], "saved Parsimony report")
        {
            AssessmentIds = responseAssessmentIds,
            JoinQuality = new ParsimonyJoinQuality("default-selection", false, 0, 0, 0, 0, 0, 0, 0,
                null, null, null, null, null),
            Notes = [],
        };
        var evidence = new
        {
            inputs = ParsimonyInputs(token, evidenceAssessmentIds),
            grammarFactsPath = "grammar-facts.sqlite",
            evidencePath = "evidence.sqlite",
            findings = Array.Empty<object>(),
            joinQuality = new ParsimonyJoinQuality("default-selection", false, 0, 0, 0, 0, 0, 0, 0,
                null, null, null, null, null),
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return new ReportRecord(reportId, null, null, JsonSerializer.Serialize(response, options),
            JsonSerializer.Serialize(evidence, options), "parsimony");
    }

    private static ParsimonyReportInputs ParsimonyInputs(BaselineToken token, IReadOnlyList<string> assessmentIds) =>
        new("bundle/1", token, "baseline", null, "model/1",
            new ParsimonyArtifactDigest(1, new string('3', 64)),
            new ParsimonyArtifactDigest(1, new string('4', 64)), null, null, assessmentIds);

    private static ProposalDifferenceSummary DifferenceSummary(string differenceId, string proposalId,
        string beforeAssessmentId, string afterAssessmentId) =>
        new(differenceId, proposalId, "trial/1", beforeAssessmentId, afterAssessmentId, "text/1", "Text", "baseline/1",
            new ProposalDifferencePolicy(), 0, 0, 0, 0, 0, 0, [], [], "pangloss", null, SidePin(), SidePin(), [], 0, [],
            "2026-10-13T00:00:00Z");

    private static ProposalDifferenceSidePin SidePin() =>
        new(null, null, "sha256:grammar", "Default", "sha256:selection", "whitespace", "1");

    // A wall-clock bound flakes under load; the statement count inside the write lock does not.
    [Fact]
    public void RecordingATrialSizedAssessmentRunsAFewStatementsPerHundredWordsWhileItHoldsTheWriteLock()
    {
        _ = NewRepository("statement-budget.fwdata", out var database);
        using var ownedDatabase = database;
        var words = Enumerable.Range(0, 1000).Select(index => new AssessedWord("w" + index, "analysed",
            Enumerable.Range(0, 3).Select(analysis => new ParsedAnalysis("cat-guid",
                ["root-" + index, "suffix-" + analysis], 0, $"sha256:{index}-{analysis}")).ToArray())).ToArray();
        var record = NewAssessment("assessment/statement-budget", null, null, "Correctness", words);
        using var connection = database.OpenConnection();
        var statements = 0;
        SQLitePCL.raw.sqlite3_trace(connection.Handle, (_, sql) =>
        {
            if (!sql.StartsWith("--", StringComparison.Ordinal)) statements++;
        }, null);

        using (var transaction = connection.BeginTransaction())
        {
            AssessmentRepository.InsertRecords(connection, transaction, [record],
                new Dictionary<string, AssessmentRepository.PlannedDelta>());
            transaction.Commit();
        }

        // 10 word and 30 analysis batches, plus BEGIN, COMMIT, the header and the id read; row at a time is 5,000.
        Assert.True(statements <= 40 + 6, $"{statements} statements recorded 1,000 words and 3,000 analyses.");
        Assert.Equal(1000L, long.Parse(Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords")));
        Assert.Equal(3000L, long.Parse(Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM ParsedAnalyses")));
    }

    [Theory]
    [InlineData(2L, true)]
    [InlineData(1L, false)]
    public void IdAllocationNeverWraps(
        long headroom, bool fits)
    {
        var repository = NewRepository($"id-allocation-{headroom}.fwdata", out var database);
        using var ownedDatabase = database;
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT OR REPLACE INTO sqlite_sequence (name, seq) VALUES ('AssessedWords', $seq);";
            command.Parameters.AddWithValue("$seq", long.MaxValue - headroom);
            command.ExecuteNonQuery();
        }
        var record = NewAssessment($"assessment/id-{headroom}", null, null, "Correctness");

        if (fits)
        {
            repository.RecordBatch([record]);
            Assert.Equal(long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Scalar(database, "SELECT CAST(MAX(AssessedWordId) AS TEXT) FROM AssessedWords"));
            return;
        }
        Assert.Throws<InvalidOperationException>(() => repository.RecordBatch([record]));
        Assert.Equal("0", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM Assessments"));
        Assert.Equal("0", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords"));
        Assert.Equal((long.MaxValue - headroom).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Scalar(database, "SELECT CAST(seq AS TEXT) FROM sqlite_sequence WHERE name = 'AssessedWords'"));
    }

    [Fact]
    public void PlanStandaloneRemovesSupersededCrossKindAssessmentWhosePascalCaseBaselineDigestIsNoLongerCurrent()
    {
        var repository = NewRepository("cross-kind-baseline-digest.fwdata", out var database);
        var oldDigest = "sha256:" + new string('a', 64);
        var curDigest = "sha256:" + new string('b', 64);
        var oldToken = JsonSerializer.Serialize(
            new SIL.Motif.Contract.Baselines.BaselineToken("id", oldDigest, "v1", "2026-01-01T00:00:00Z", oldDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        var curToken = JsonSerializer.Serialize(
            new SIL.Motif.Contract.Baselines.BaselineToken("id", curDigest, "v1", "2026-01-02T00:00:00Z", curDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());

        // Seed curDigest as current Baseline while older-Baseline standalone assessments remain across kinds.
        var bDir = Path.Combine(_root, "b");
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion,
                    CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ('k', 'id', $sem, 'v1', '2026-01-02T00:00:00Z', $cur, $rootDir, $fwData,
                    '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$sem", curDigest);
            command.Parameters.AddWithValue("$cur", curDigest);
            command.Parameters.AddWithValue("$rootDir", bDir);
            command.Parameters.AddWithValue("$fwData", Path.Combine(bDir, "x.fwdata"));
            command.ExecuteNonQuery();
        }
        repository.Record(NewAssessment("stand/old-cov", null, null, "Coverage", savedUtc: "2026-01-01T00:00:00Z") with
        {
            BaselineToken = oldToken,
        });
        repository.Record(NewAssessment("stand/old-corr", null, null, "Correctness", savedUtc: "2026-01-01T00:00:00Z") with
        {
            BaselineToken = oldToken,
        });
        repository.Record(NewAssessment("stand/cur-cov", null, null, "Coverage", savedUtc: "2026-01-02T00:00:00Z") with
        {
            BaselineToken = curToken,
        });

        using (var lease = ProjectParseLease.TryAcquire(database)!)
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var removed = AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, ["stand/cur-cov"]);
            transaction.Commit();
            Assert.Equal(2, removed);
        }

        Assert.Throws<KeyNotFoundException>(() => repository.Get("stand/old-cov"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("stand/old-corr"));
        Assert.Equal("stand/cur-cov", repository.Get("stand/cur-cov").AssessmentId);
    }

    private static string Scalar(MotifDatabase database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public void DeltaOverlayDeduplicatesPayloadsAndRoundTripsAcrossAllReadPaths()
    {
        var repo = (AssessmentRepository)NewRepository("delta-overlay.fwdata", out var database);
        using var owned = database;
        var baseWords = Enumerable.Range(0, 30).Select(i =>
        {
            var word = $"w{i:D2}";
            var fixture = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word(word, i % 2 == 0);
            return new AssessedWord(word, fixture.Outcome,
                [new ParsedAnalysis("cat-" + i, ["11111111-1111-1111-1111-111111111111"], 0, "sha256:" + i)],
                ElapsedMs: 10 + i, RawSignature: "sig-" + i)
            {
                Morphology = fixture.Morphology! with { Index = i, ElapsedMs = 10 + i },
                Correctness = fixture.Correctness,
                ProjectStanding = "approved",
                OccurrenceCount = i + 1,
                ReadingGrades = ["grade-" + i],
                ParserWork = 100 + i,
            };
        }).ToArray();

        var scopeJson = ScopeCodec.Write(new StoredScope.Trial(
            "all", baseWords.Select(w => w.Word).ToArray(), [AssessmentKind.Coverage, AssessmentKind.Correctness],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var baseSelection = Selection.Create("sel", baseWords.Select(w => w.Word).ToArray());
        repo.Record(NewAssessment("base-0", null, null, "Correctness", baseWords) with
        {
            ScopeJson = scopeJson,
            Subject = new AssessmentSubject.Words(baseSelection, "whitespace", "1"),
        });

        var payloadsAfterBase = long.Parse(Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessmentWordPayloads;"),
            System.Globalization.CultureInfo.InvariantCulture);

        // Delta: drop w29, keep w00..w24, mutate w25..w28, add w30.
        var deltaList = new List<AssessedWord>();
        for (var i = 0; i < 25; i++)
        {
            var bw = baseWords[i];
            deltaList.Add(bw with
            {
                ElapsedMs = 999,
                Morphology = bw.Morphology! with { ElapsedMs = 999, Index = i + 100 },
            });
        }
        for (var i = 25; i < 27; i++)
        {
            deltaList.Add(baseWords[i] with { ParserWork = 500 + i, ElapsedMs = 888 });
        }
        for (var i = 27; i < 29; i++)
        {
            var bw = baseWords[i];
            deltaList.Add(bw with
            {
                Outcome = "no-analysis",
                Analyses = [],
                Morphology = bw.Morphology! with { Analyses = [], ElapsedMs = 55 },
                ParserWork = 777,
            });
        }
        var addedWord = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("w30", true);
        deltaList.Add(addedWord with { ElapsedMs = 12, ParserWork = 42 });

        var deltaSelection = Selection.Create("sel", deltaList.Select(w => w.Word).ToArray());
        var deltaScopeJson = ScopeCodec.Write(new StoredScope.Trial(
            "all", deltaSelection.Words, [AssessmentKind.Coverage, AssessmentKind.Correctness],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        repo.Record(NewAssessment("delta-1", null, null, "Correctness", deltaList) with
        {
            BaseAssessmentId = "base-0",
            ScopeJson = deltaScopeJson,
            Subject = new AssessmentSubject.Words(deltaSelection, "whitespace", "1"),
        });

        Assert.Equal("3", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords WHERE AssessmentId = 'delta-1';"));
        var storedScopeCol = Scalar(database, "SELECT COALESCE(ScopeJson, '') FROM Assessments WHERE AssessmentId = 'delta-1';");
        Assert.Empty(JsonNode.Parse(storedScopeCol)!["words"]!.AsArray());

        var loaded = repo.Get("delta-1");
        Assert.Equal("base-0", loaded.BaseAssessmentId);
        Assert.Equal(deltaScopeJson, loaded.ScopeJson);
        Assert.Equal(deltaList.Count, loaded.Words!.Count);
        Assert.Equal(deltaList.Select(w => w.Word), loaded.Words.Select(w => w.Word));
        Assert.Equal(525L, loaded.Words[25].ParserWork);
        Assert.Equal(526L, loaded.Words[26].ParserWork);
        Assert.Equal("no-analysis", loaded.Words[27].Outcome);
        Assert.Empty(loaded.Words[27].Analyses);
        Assert.Equal("w30", loaded.Words[^1].Word);

        var reuse = repo.ReadWordReuseFacts("delta-1", new HashSet<string>(["w00", "w25", "w29", "w30"], StringComparer.Ordinal))!;
        Assert.Equal(deltaList.Count, reuse.Count);
        Assert.False(reuse.AnyIncomplete);
        Assert.Equal(deltaList.Select(w => w.Word).Order(StringComparer.Ordinal).ToArray(), reuse.Words.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["w00", "w25", "w30"], reuse.CompleteWords!.Order(StringComparer.Ordinal).ToArray());

        var beforeView = repo.GetForTrialBefore("delta-1");
        Assert.Equal(deltaList.Count, beforeView.Words!.Count);
        Assert.Equal(525L, beforeView.Words[25].ParserWork);
        Assert.Equal("no-analysis", beforeView.Words[27].Outcome);

        var subset = repo.ReadBaselineAssessmentWords("Correctness", "{\"baseline\":true}", ["delta-1"], ["w26", "w02", "w29"]);
        var subsetWords = Assert.Single(subset).Words!;
        Assert.Equal(["w02", "w26"], subsetWords.Select(w => w.Word).ToArray());
        Assert.Equal(526L, subsetWords[1].ParserWork);
        Assert.True(payloadsAfterBase > 0);
    }

    [Fact]
    public void TenConsecutiveApplyPromotionsCompactAtDepthEightAndPruneAncestors()
    {
        var repo = (AssessmentRepository)NewRepository("depth-8-compaction.fwdata", out var database);
        using var owned = database;
        var proposalId = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposalId.Value);

        var payloadsBeforePromote = 0L;
        ProposalCompareExports.RunPromotionChain(repo, "a", 20, "{}", "parser-sha", proposalId,
            (step, id, prev) =>
            {
                if (step != AssessmentRepository.MaxDeltaDepth)
                {
                    Assert.Equal(prev, repo.GetHeader(id)!.BaseAssessmentId);
                }
                else
                {
                    Assert.Null(repo.GetHeader(id)!.BaseAssessmentId);
                    Assert.Equal("20", Scalar(database, $"SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords WHERE AssessmentId = '{id}';"));
                    repo.DeleteByProposal(proposalId, exceptAssessmentId: id);
                    Assert.Throws<KeyNotFoundException>(() => repo.Get("a1"));
                    Assert.Throws<KeyNotFoundException>(() => repo.Get("a7"));
                }
                if (step < AssessmentRepository.MaxDeltaDepth)
                {
                    repo.DeleteByProposal(proposalId, exceptAssessmentId: id);
                    Assert.NotNull(repo.GetHeader("a0"));
                    if (step >= 2) Assert.NotNull(repo.GetHeader("a1"));
                }
                payloadsBeforePromote = long.Parse(Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessmentWordPayloads;"));
            });
        Assert.True(payloadsBeforePromote > 0);
        var tip = repo.Get("a10");
        Assert.Equal(20, tip.Words!.Count);
        Assert.Equal("no-analysis", tip.Words[10].Outcome);
        Assert.Equal(110, tip.Words[10].ParserWork);
        Assert.Equal("analysed", tip.Words[15].Outcome);
    }

    [Fact]
    public void PromoteToCurrentCompactsEarlyWhenDeltaExceedsTwentyFivePercentOfBase()
    {
        var repo = (AssessmentRepository)NewRepository("ratio-compaction.fwdata", out var database);
        using var owned = database;
        var baseWords = Enumerable.Range(0, 20).Select(i =>
            SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word($"w{i:D2}", true) with { ElapsedMs = 5 }).ToArray();
        var selection = Selection.Create("sel", baseWords.Select(w => w.Word).ToArray());

        repo.Record(NewAssessment("base-ratio", null, null, "Coverage", baseWords) with
        {
            Subject = new AssessmentSubject.Words(selection, "whitespace", "1"),
        });

        var changedWords = baseWords.Select((w, i) => i < 6 ? w with { Outcome = "no-analysis" } : w).ToArray();
        repo.Record(NewAssessment("delta-ratio", null, null, "Coverage", changedWords) with
        {
            BaseAssessmentId = "base-ratio",
            Subject = new AssessmentSubject.Words(selection, "whitespace", "1"),
        });
        Assert.Equal("6", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords WHERE AssessmentId = 'delta-ratio';"));

        repo.PromoteToCurrent("delta-ratio");

        Assert.Null(repo.GetHeader("delta-ratio")!.BaseAssessmentId);
        Assert.Equal("20", Scalar(database, "SELECT CAST(COUNT(*) AS TEXT) FROM AssessedWords WHERE AssessmentId = 'delta-ratio';"));
        var restored = repo.Get("delta-ratio").Words!;
        Assert.Equal(20, restored.Count);
        Assert.Equal(6, restored.Count(w => w.Outcome == "no-analysis"));
    }

    private IAssessmentRepository NewRepository(string fileName, out MotifDatabase database)
    {
        var project = new ProjectLocator(Path.Combine(_root, fileName), Path.GetFileNameWithoutExtension(fileName));
        database = MotifDatabase.OpenOwned(
            Path.Combine(_root, Path.GetFileNameWithoutExtension(fileName) + ".motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _databases.Add(database);
        return new AssessmentRepository(database);
    }

    [Fact]
    public void PlanStandaloneProtectsFullCorpusPriorBaselineUntilCurrentReachesItsCoverageAndNeverLetsPartialEvictWider()
    {
        var repository = NewRepository("baseline-coverage-retention.fwdata", out var database);
        using var owned = database;
        var oldDigest = "sha256:" + new string('1', 64);
        var curDigest = "sha256:" + new string('2', 64);
        var oldToken = JsonSerializer.Serialize(
            new SIL.Motif.Contract.Baselines.BaselineToken("id", oldDigest, "v1", "2026-01-01T00:00:00Z", oldDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        var curToken = JsonSerializer.Serialize(
            new SIL.Motif.Contract.Baselines.BaselineToken("id", curDigest, "v1", "2026-01-02T00:00:00Z", curDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        static AssessedWord[] MakeWords(int count, int offset = 0) =>
            Enumerable.Range(offset, count).Select(i => new AssessedWord($"w{i:D3}", "analysed", [])).ToArray();

        // Baseline A has a full-corpus 50-word standalone assessment; switch Baselines to B.
        repository.Record(NewAssessment("base-a-full", null, null, "Coverage", MakeWords(50),
            "2026-01-01T00:00:00Z") with { BaselineToken = oldToken });
        var bDir = Path.Combine(_root, "b-cur");
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion,
                    CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ('k', 'id', $sem, 'v1', '2026-01-02T00:00:00Z', $cur, $rootDir, $fwData,
                    '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$sem", curDigest);
            command.Parameters.AddWithValue("$cur", curDigest);
            command.Parameters.AddWithValue("$rootDir", bDir);
            command.Parameters.AddWithValue("$fwData", Path.Combine(bDir, "x.fwdata"));
            command.ExecuteNonQuery();
        }

        // Save two partial affected-scope Before batches on Baseline B (30 words + 10 words).
        repository.Record(NewAssessment("base-b-part1", null, null, "Coverage", MakeWords(30),
            "2026-01-02T00:01:00Z") with { BaselineToken = curToken });
        repository.Record(NewAssessment("base-b-part2", null, null, "Coverage", MakeWords(10, 30),
            "2026-01-02T00:02:00Z") with { BaselineToken = curToken });

        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(0, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }

        Assert.Equal("base-a-full", repository.Get("base-a-full").AssessmentId);
        Assert.Equal("base-b-part1", repository.Get("base-b-part1").AssessmentId);
        Assert.Equal("base-b-part2", repository.Get("base-b-part2").AssessmentId);

        // Adding a smaller 3rd partial batch prunes only part2 while preserving full A and widest B (part1).
        repository.Record(NewAssessment("base-b-part3", null, null, "Coverage", MakeWords(5, 30),
            "2026-01-02T00:03:00Z") with { BaselineToken = curToken });
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(1, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("base-b-part2"));
        Assert.Equal("base-a-full", repository.Get("base-a-full").AssessmentId);
        Assert.Equal("base-b-part1", repository.Get("base-b-part1").AssessmentId);
        Assert.Equal("base-b-part3", repository.Get("base-b-part3").AssessmentId);

        // Once Baseline B reaches full coverage (>= 50 words), Baseline A and the partial batches are pruned.
        repository.Record(NewAssessment("base-b-full", null, null, "Coverage", MakeWords(50),
            "2026-01-02T00:04:00Z") with { BaselineToken = curToken });
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(3, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("base-a-full"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("base-b-part1"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("base-b-part3"));
        Assert.Equal("base-b-full", repository.Get("base-b-full").AssessmentId);
    }

    [Fact]
    public void SupersededReleasedTrialStopsPinningStaleBeforeAssessmentsWhileLatestEvictedTrialKeepsPins()
    {
        var repository = NewRepository("superseded-released-pins.fwdata", out var database);
        using var owned = database;
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);

        // Record standalone before assessments (same word count so only holds keep old ones alive) + live after-2.
        repository.Record(NewAssessment("before-1", null, null, "Coverage", savedUtc: "2026-01-01T00:01:00Z"));
        repository.Record(NewAssessment("before-2", null, null, "Coverage", savedUtc: "2026-01-01T00:02:00Z"));
        repository.Record(NewAssessment("before-latest", null, null, "Coverage", savedUtc: "2026-01-01T00:03:00Z"));
        repository.Record(NewAssessment("before-current", null, null, "Coverage", savedUtc: "2026-01-01T00:04:00Z"));
        repository.Record(NewAssessment("after-2", proposal, "sha256:intent", "Coverage", savedUtc: "2026-01-01T00:02:30Z"));
        repository.Record(NewAssessment("after-3", proposal, "sha256:intent", "Coverage", savedUtc: "2026-01-01T00:03:30Z"));

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $$"""
                INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, ResultJson, TrialProposalId)
                VALUES
                  ('job-1', 'k', 'trial', 'completed', 'job-1', '2026-01-01T00:01:00Z', '2026-01-01T00:01:00Z',
                   '{"assessmentIds":["after-1-deleted"]}', '{{proposal.Value}}'),
                  ('job-2', 'k', 'trial', 'completed', 'job-2', '2026-01-01T00:02:00Z', '2026-01-01T00:02:00Z',
                   '{"assessmentIds":["after-2"]}', '{{proposal.Value}}'),
                  ('job-3', 'k', 'trial', 'completed', 'job-3', '2026-01-01T00:03:00Z', '2026-01-01T00:03:00Z',
                   '{"assessmentIds":["after-3"]}', '{{proposal.Value}}');
                INSERT INTO JobPayloads (JobId, InputJson)
                VALUES
                  ('job-1', '{"baselineAssessmentIds":["before-1"]}'),
                  ('job-2', '{"baselineAssessmentIds":["before-2"]}'),
                  ('job-3', '{"baselineAssessmentIds":["before-latest"]}');
                INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest,
                    SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc, ProvenanceJson)
                VALUES
                  ('rep-1', 'k', '{{proposal.Value}}', 'job-1', 'm1', '{}', 's1', '[]', 0, 0,
                   '2026-01-01T00:01:00Z', '{"beforeAssessmentIds":["before-1"]}'),
                  ('rep-2', 'k', '{{proposal.Value}}', 'job-2', 'm2', '{}', 's2', '[]', 0, 0,
                   '2026-01-01T00:02:00Z', '{"beforeAssessmentIds":["before-2"]}'),
                  ('rep-3', 'k', '{{proposal.Value}}', 'job-3', 'm3', '{}', 's3', '[]', 0, 0,
                   '2026-01-01T00:03:00Z', '{"beforeAssessmentIds":["before-latest"]}');
                """;
            command.ExecuteNonQuery();
        }

        // First verify the cached RetentionCache path matches expectations without deleting.
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        using (var plan = new RetentionPlan(connection, transaction))
        {
            var cache = new AssessmentRetention.RetentionCache(connection, transaction);
            var planned = AssessmentRetention.PlanStandalone(connection, transaction, plan,
                AssessmentRetention.StandaloneRetainedPerKind, [], out _, default, null, cache);
            Assert.Equal(1, planned);
            var kept = AssessmentRetention.ExplainKept(connection, transaction, [], cache);
            Assert.True(kept.GetValueOrDefault("report") > 0 || kept.GetValueOrDefault("openTrial") > 0);
        }

        // Then execute the uncached SweepStandalone path and confirm exact survivors.
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(1, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("before-1"));
        Assert.Equal("before-2", repository.Get("before-2").AssessmentId);
        Assert.Equal("before-latest", repository.Get("before-latest").AssessmentId);
        Assert.Equal("before-current", repository.Get("before-current").AssessmentId);
    }

    [Fact]
    public void MultiReportJobWhoseNewestReportIsLatestForOpenProposalStaysPinnedAndEmptyResultIsSkipped()
    {
        var repository = NewRepository("multi-report-job-pin.fwdata", out var database);
        using var owned = database;
        var proposal = CanonicalId.Mint("proposal/");
        SeedProposal(database, proposal.Value);

        repository.Record(NewAssessment("before-1", null, null, "Coverage", savedUtc: "2026-01-01T00:01:00Z"));
        repository.Record(NewAssessment("before-2", null, null, "Coverage", savedUtc: "2026-01-01T00:02:00Z"));
        repository.Record(NewAssessment("before-empty", null, null, "Coverage", savedUtc: "2026-01-01T00:03:00Z"));
        repository.Record(NewAssessment("before-current", null, null, "Coverage", savedUtc: "2026-01-01T00:04:00Z"));

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $$"""
                INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, ResultJson, TrialProposalId)
                VALUES
                  ('job-1', 'k', 'trial', 'completed', 'job-1', '2026-01-01T00:01:00Z', '2026-01-01T00:01:00Z',
                   '{"assessmentIds":["after-1-deleted"]}', '{{proposal.Value}}'),
                  ('job-2', 'k', 'trial', 'completed', 'job-2', '2026-01-01T00:02:00Z', '2026-01-01T00:02:00Z',
                   '{"assessmentIds":["after-2-deleted"]}', '{{proposal.Value}}'),
                  ('job-empty', 'k', 'trial', 'completed', 'job-empty', '2026-01-01T00:00:30Z', '2026-01-01T00:00:30Z',
                   '{"assessmentIds":[]}', '{{proposal.Value}}');
                INSERT INTO JobPayloads (JobId, InputJson)
                VALUES
                  ('job-1', '{"baselineAssessmentIds":["before-1"]}'),
                  ('job-2', '{"baselineAssessmentIds":["before-2"]}'),
                  ('job-empty', '{"baselineAssessmentIds":["before-empty"]}');
                INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest,
                    SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc, ProvenanceJson)
                VALUES
                  ('rep-empty', 'k', '{{proposal.Value}}', 'job-empty', 'me', '{}', 'se', '[]', 0, 0,
                   '2026-01-01T00:00:30Z', '{"beforeAssessmentIds":["before-empty"]}'),
                  ('rep-1a', 'k', '{{proposal.Value}}', 'job-1', 'm1a', '{}', 's1a', '[]', 0, 0,
                   '2026-01-01T00:01:00Z', '{"beforeAssessmentIds":["before-1"]}'),
                  ('rep-2', 'k', '{{proposal.Value}}', 'job-2', 'm2', '{}', 's2', '[]', 0, 0,
                   '2026-01-01T00:02:00Z', '{"beforeAssessmentIds":["before-2"]}'),
                  ('rep-1b', 'k', '{{proposal.Value}}', 'job-1', 'm1b', '{}', 's1b', '[]', 0, 0,
                   '2026-01-01T00:03:00Z', '{"beforeAssessmentIds":["before-1"]}');
                """;
            command.ExecuteNonQuery();
        }

        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var released = SupersededTrials.FindReleasedReportJobs(connection, transaction,
                new HashSet<string>(["before-1", "before-2", "before-empty", "before-current"], StringComparer.Ordinal));
            Assert.Equal(["job-2"], released.Order(StringComparer.Ordinal).ToArray());
        }

        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(1, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("before-2"));
        Assert.Equal("before-1", repository.Get("before-1").AssessmentId);
        Assert.Equal("before-empty", repository.Get("before-empty").AssessmentId);
        Assert.Equal("before-current", repository.Get("before-current").AssessmentId);
    }

    [Fact]
    public void PlanStandaloneRetainsPriorCorrectnessCompanionBoundViaWordSetOwnerDuringPartialCurrentBaseline()
    {
        var repository = NewRepository("prior-correctness-companion.fwdata", out var database);
        using var owned = database;
        var oldDigest = "sha256:" + new string('3', 64);
        var curDigest = "sha256:" + new string('4', 64);
        var oldToken = JsonSerializer.Serialize(
            new SIL.Motif.Contract.Baselines.BaselineToken("id", oldDigest, "v1", "2026-01-01T00:00:00Z", oldDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        var curToken = JsonSerializer.Serialize(
            new SIL.Motif.Contract.Baselines.BaselineToken("id", curDigest, "v1", "2026-01-02T00:00:00Z", curDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        static AssessedWord[] MakeWords(int count) =>
            Enumerable.Range(0, count).Select(i => new AssessedWord($"w{i:D3}", "analysed", [])).ToArray();

        var fullWords = MakeWords(50);
        repository.RecordBatch([
            NewAssessment("a-cov", null, null, "Coverage", fullWords, "2026-01-01T00:00:00Z") with { BaselineToken = oldToken },
            NewAssessment("a-cor", null, null, "Correctness", fullWords, "2026-01-01T00:00:01Z") with { BaselineToken = oldToken },
        ]);
        var bDir = Path.Combine(_root, "b-pair");
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion,
                    CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ('k', 'id', $sem, 'v1', '2026-01-02T00:00:00Z', $cur, $rootDir, $fwData,
                    '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$sem", curDigest);
            command.Parameters.AddWithValue("$cur", curDigest);
            command.Parameters.AddWithValue("$rootDir", bDir);
            command.Parameters.AddWithValue("$fwData", Path.Combine(bDir, "x.fwdata"));
            command.ExecuteNonQuery();
        }
        var partialWords = MakeWords(10);
        repository.RecordBatch([
            NewAssessment("b-cov", null, null, "Coverage", partialWords, "2026-01-02T00:01:00Z") with { BaselineToken = curToken },
            NewAssessment("b-cor", null, null, "Correctness", partialWords, "2026-01-02T00:01:01Z") with { BaselineToken = curToken },
        ]);

        using var lease = ProjectParseLease.TryAcquire(database)!;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(0, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Equal("a-cov", repository.Get("a-cov").AssessmentId);
        Assert.Equal("a-cor", repository.Get("a-cor").AssessmentId);

        // Once current Baseline has full Coverage and partial Correctness, prior Correctness stays until matched.
        repository.Record(NewAssessment("b-cov-full", null, null, "Coverage", fullWords, "2026-01-02T00:02:00Z")
            with { BaselineToken = curToken });
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(2, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("a-cov"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("b-cov"));
        Assert.Equal("a-cor", repository.Get("a-cor").AssessmentId);
        Assert.Equal("b-cor", repository.Get("b-cor").AssessmentId);
        Assert.Equal("b-cov-full", repository.Get("b-cov-full").AssessmentId);

        // Full Correctness on current Baseline releases the prior Correctness companion too.
        repository.Record(NewAssessment("b-cor-full", null, null, "Correctness", fullWords, "2026-01-02T00:03:00Z")
            with { BaselineToken = curToken });
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(2, AssessmentRetention.SweepStandalone(
                connection, transaction, lease, AssessmentRetention.StandaloneRetainedPerKind, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => repository.Get("a-cor"));
        Assert.Throws<KeyNotFoundException>(() => repository.Get("b-cor"));
        Assert.Equal("b-cov-full", repository.Get("b-cov-full").AssessmentId);
        Assert.Equal("b-cor-full", repository.Get("b-cor-full").AssessmentId);
    }

    private static void SeedProposal(MotifDatabase database, string proposalId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) " +
            "VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", proposalId);
        command.ExecuteNonQuery();
    }

    private static NewAssessmentRecord NewAssessment(
        string assessmentId, CanonicalId? proposalId, string? proposalIntentDigest, string kind,
        IReadOnlyList<AssessedWord>? words = null, string? savedUtc = null)
    {
        var selection = Selection.Create("selection-1", ["bo", "za"]);
        return new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: proposalId,
            ProposalIntentDigest: proposalIntentDigest,
            Assessor: "pangloss",
            Kind: kind,
            ScopeJson: "{\"words\":\"all\"}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(selection, "whitespace", "1"),
            BaselineToken: "{\"baseline\":true}",
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words ??
            [
                new AssessedWord("bo", "complete", [new ParsedAnalysis("cat-guid", ["guid-root"], 0, "sha256:identity")]),
                new AssessedWord("za", "incomplete", [])
            ]),
            SavedUtc: savedUtc
        );
    }

    public void Dispose()
    {
        // An open store keeps its pooled database handles, which Windows will not let a delete pass.
        foreach (var database in _databases) database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
