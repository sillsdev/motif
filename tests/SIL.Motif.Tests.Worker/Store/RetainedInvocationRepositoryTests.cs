using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class RetainedInvocationRepositoryTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-retained-invocations-");

    public RetainedInvocationRepositoryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void InvalidAggregateOrMemberLeavesNoRowsBehind()
    {
        using var database = OpenDatabase("atomic.fwdata");
        var repository = new RetainedInvocationRepository(database);
        var retained = NewRetained("atomic");
        var first = NewAssessment("atomic-parse", "Coverage", "atomic");
        var invalid = first with { AssessmentId = "atomic-stats", Kind = "WrongKind" };

        Assert.Throws<InvalidDataException>(() => repository.Record(retained, [first, invalid]));

        using var connection = database.OpenConnection();
        Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM RetainedInvocations;"));
        Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM RetainedInvocationMembers;"));
        Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM Assessments;"));
    }

    [Fact]
    public void GrammarSourceMustMatchSharedInvocationSourceBytes()
    {
        using var database = OpenDatabase("grammar-source.fwdata");
        var repository = new RetainedInvocationRepository(database);
        var assessment = NewAssessment("grammar-assessment", "Coverage", "grammar") with
        {
            GrammarSourceSha256 = "sha256:wrong",
        };

        Assert.Throws<InvalidDataException>(() => repository.Record(NewRetained("grammar"), [assessment]));
    }

    [Fact]
    public void MissingIdentityNamesTheRetainedField()
    {
        using var database = OpenDatabase("missing-identity.fwdata");
        var repository = new RetainedInvocationRepository(database);

        var exception = Assert.Throws<InvalidDataException>(() => repository.Record(
            NewRetained("missing-identity") with { ProjectKey = "" },
            [NewAssessment("missing-identity-assessment", "Coverage", "missing-identity")]));

        Assert.Contains(nameof(RetainedInvocationRecord.ProjectKey), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MemberInsertFailureRollsBackEarlierMembersAndAggregate()
    {
        using var database = OpenDatabase("atomic-insert.fwdata");
        var repository = new RetainedInvocationRepository(database);
        var retained = NewRetained("atomic") with
        {
            Members = [new RetainedInvocationMember("Coverage", "atomic-parse"),
                new RetainedInvocationMember("Correctness", "atomic-correctness")]
        };
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER FailSecondRetainedMember
                AFTER INSERT ON RetainedInvocationMembers
                WHEN NEW.Kind = 'Correctness'
                BEGIN SELECT RAISE(ABORT, 'forced member failure'); END;
                """;
            command.ExecuteNonQuery();
        }

        Assert.Throws<SqliteException>(() => repository.Record(retained, [
            NewAssessment("atomic-parse", "Coverage", "atomic"),
            NewAssessment("atomic-correctness", "Correctness", "atomic")
        ]));

        using var verificationConnection = database.OpenConnection();
        Assert.Equal(0L, Scalar(verificationConnection, "SELECT COUNT(*) FROM RetainedInvocations;"));
        Assert.Equal(0L, Scalar(verificationConnection, "SELECT COUNT(*) FROM RetainedInvocationMembers;"));
        Assert.Equal(0L, Scalar(verificationConnection, "SELECT COUNT(*) FROM Assessments;"));
        Assert.Equal(0L, Scalar(verificationConnection, "SELECT COUNT(*) FROM WordResults;"));
        Assert.Equal(0L, Scalar(verificationConnection, "SELECT COUNT(*) FROM AssessmentInvocations;"));
    }

    [Fact]
    public void IdenticalResolvedWordsRemainDistinctWhenSelectionInputsDiffer()
    {
        using var database = OpenDatabase("different-inputs.fwdata");
        var repository = new RetainedInvocationRepository(database);
        var first = NewRetained("first") with
        {
            Selection = NewSelectionDescriptor([Guid.Empty], [], false, false, null, null)
        };
        var second = NewRetained("second") with
        {
            Selection = NewSelectionDescriptor([], ["word"], false, false, null, null)
        };

        repository.Record(first, [NewAssessment("first-assessment", "Coverage", "first")]);
        repository.Record(second, [NewAssessment("second-assessment", "Coverage", "second")]);

        var records = repository.List("different-inputs");
        Assert.Equal(["first", "second"], records.Select(record => record.InvocationId));
        Assert.NotEqual(records[0].Selection.TextIds, records[1].Selection.TextIds);
        Assert.NotEqual(records[0].Selection.PastedWords, records[1].Selection.PastedWords);
        Assert.Equal(records[0].Selection.ResolvedWords, records[1].Selection.ResolvedWords);
        Assert.NotEqual(records[0].Selection.DescriptorSha256, records[1].Selection.DescriptorSha256);
    }

    [Fact]
    public void GetAndListValidateAfterRepositoryReopen()
    {
        var path = Path.Combine(_root, "reopen.motif.db");
        var project = Locator("reopen.fwdata");
        using (var database = MotifDatabase.OpenOwned(path, project, MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            var repository = new RetainedInvocationRepository(database);
            repository.Record(NewRetained("reopen") with { ProjectKey = "project" },
                [NewAssessment("reopen-assessment", "Coverage", "reopen")]);
        }

        using var reopened = MotifDatabase.OpenOwned(path, project, MotifSchema.CurrentSchema, new Version(1, 0));
        var reopenedRepository = new RetainedInvocationRepository(reopened);
        Assert.Equal("reopen", reopenedRepository.Get("reopen").InvocationId);
        Assert.Single(reopenedRepository.List("project"));
    }

    [Fact]
    public void WrongMemberIdentityIsRefusedOnRead()
    {
        using var database = OpenDatabase("wrong-member.fwdata");
        var repository = new RetainedInvocationRepository(database);
        repository.Record(NewRetained("retained"),
            [NewAssessment("retained-assessment", "Coverage", "retained")]);
        new AssessmentRepository(database).Record(NewAssessment("other", "Coverage", "other"));

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE RetainedInvocationMembers SET AssessmentId = 'other' WHERE InvocationId = 'retained';";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => repository.Get("retained"));
    }

    [Fact]
    public void ArtifactReferenceToAnotherValidInvocationIsRefusedByGetAndList()
    {
        using var database = OpenDatabase("wrong-artifact.fwdata");
        var repository = new RetainedInvocationRepository(database);
        repository.Record(NewRetained("first"), [NewAssessment("first-assessment", "Coverage", "first")]);
        repository.Record(NewRetained("second"), [NewAssessment("second-assessment", "Coverage", "second")]);

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE RetainedInvocations SET ArtifactInvocationId = 'second' " +
                "WHERE InvocationId = 'first';";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => repository.Get("first"));
        Assert.Throws<InvalidDataException>(() => repository.List("different-inputs"));
    }

    [Fact]
    public void WrongResolvedHashIsRefusedOnWriteEvenWhenDescriptorDigestMatches()
    {
        using var database = OpenDatabase("wrong-resolved-hash.fwdata");
        var repository = new RetainedInvocationRepository(database);
        var selection = NewSelectionDescriptor([], ["word"], false, false, null, null) with
        {
            ResolvedSha256 = "sha256:" + new string('f', 64)
        };
        selection = selection with { DescriptorSha256 = SelectionDescriptorDigest.Compute(selection) };
        var assessment = NewAssessment("wrong-resolved-hash-assessment", "Coverage", "wrong-resolved-hash") with
        { Subject = ((AssessmentSubject.Words)NewAssessment("wrong-resolved-hash-assessment", "Coverage", "wrong-resolved-hash").Subject) with { Selection = new Selection("project", ["word"], selection.ResolvedSha256) } };

        Assert.Throws<InvalidDataException>(() => repository.Record(
            NewRetained("wrong-resolved-hash") with { Selection = selection }, [assessment]));
    }

    [Fact]
    public void NoncanonicalResolvedWordsAreRefusedOnReadWhenDescriptorDigestMatches()
    {
        using var database = OpenDatabase("noncanonical-resolved-words.fwdata");
        var repository = new RetainedInvocationRepository(database);
        repository.Record(NewRetained("noncanonical-resolved-words"),
            [NewAssessment("noncanonical-resolved-words-assessment", "Coverage", "noncanonical-resolved-words")]);

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            var selectionJson = (string)Scalar(connection,
                "SELECT SelectionDescriptorJson FROM RetainedInvocations " +
                "WHERE InvocationId = 'noncanonical-resolved-words';")!;
            var selection = JsonSerializer.Deserialize<SelectionDescriptor>(selectionJson)! with
            {
                ResolvedWords = ["z-word", "word", "word"],
            };
            selection = selection with
            {
                ResolvedSha256 = Selection.Create("project", selection.ResolvedWords).Sha256,
            };
            selection = selection with { DescriptorSha256 = SelectionDescriptorDigest.Compute(selection) };
            command.CommandText = "UPDATE RetainedInvocations SET SelectionDescriptorJson = $selection, " +
                "SelectionDescriptorSha256 = $digest WHERE InvocationId = 'noncanonical-resolved-words';";
            command.Parameters.AddWithValue("$selection", JsonSerializer.Serialize(selection));
            command.Parameters.AddWithValue("$digest", selection.DescriptorSha256);
            command.ExecuteNonQuery();
        }

        Assert.Equal("A retained Selection descriptor has invalid resolved words or hash.",
            Assert.Throws<InvalidDataException>(() => repository.Get("noncanonical-resolved-words")).Message);
        Assert.Equal("A retained Selection descriptor has invalid resolved words or hash.",
            Assert.Throws<InvalidDataException>(() => repository.List("different-inputs")).Message);
    }

    [Fact]
    public void SelectionDescriptorCorruptionIsRefusedByGetAndList()
    {
        using var database = OpenDatabase("corrupt-selection.fwdata");
        var repository = new RetainedInvocationRepository(database);
        repository.Record(NewRetained("corrupt-selection"),
            [NewAssessment("corrupt-selection-assessment", "Coverage", "corrupt-selection")]);

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE RetainedInvocations SET SelectionDescriptorJson = " +
                "REPLACE(SelectionDescriptorJson, 'word', 'tampered') WHERE InvocationId = 'corrupt-selection';";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => repository.Get("corrupt-selection"));
        Assert.Throws<InvalidDataException>(() => repository.List("different-inputs"));
    }

    [Fact]
    public void MissingMemberIsRefusedOnRead()
    {
        using var database = OpenDatabase("missing-member.fwdata");
        var repository = new RetainedInvocationRepository(database);
        repository.Record(NewRetained("retained"), [NewAssessment("retained-assessment", "Coverage", "retained")]);

        using (var connection = database.OpenConnection())
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = OFF;";
            pragma.ExecuteNonQuery();
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM RetainedInvocationMembers WHERE InvocationId = 'retained';";
            delete.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => repository.Get("retained"));
    }

    [Fact]
    public void RetainedRunKeepsItsBaselineReferenceWhenAnotherRunUsesAnotherBaseline()
    {
        using var database = OpenDatabase("baseline-refresh.fwdata");
        var repository = new RetainedInvocationRepository(database);
        var baselineA = NewBaseline('b');
        var baselineB = NewBaseline('c');
        repository.Record(NewRetained("run-a", baselineA) with
        {
            BaselineRootDirectory = "C:/managed/baseline-a",
            BaselineFwDataPath = "C:/managed/baseline-a/project.fwdata"
        }, [NewAssessment("run-a-assessment", "Coverage", "run-a", baselineA)]);
        repository.Record(NewRetained("run-b", baselineB) with
        {
            BaselineRootDirectory = "C:/managed/baseline-b",
            BaselineFwDataPath = "C:/managed/baseline-b/project.fwdata"
        }, [NewAssessment("run-b-assessment", "Coverage", "run-b", baselineB)]);

        var runA = repository.Get("run-a");
        Assert.Equal(baselineA, runA.BaselineToken);
        Assert.Equal("C:/managed/baseline-a", runA.BaselineRootDirectory);
        Assert.Equal("C:/managed/baseline-a/project.fwdata", runA.BaselineFwDataPath);
    }

    [Fact]
    public void StandaloneSweepKeepsAnInvocationTogetherAndRemovesItWhenNoMemberIsRetained()
    {
        using var database = OpenDatabase("sweep-invocation.fwdata");
        var allWordforms = new SelectionDescriptor(
            [], [], true, false, null, null,
            ["word"], Selection.Create("project", ["word"]).Sha256, [new("all-wordforms", 1)]);
        allWordforms = allWordforms with { DescriptorSha256 = SelectionDescriptorDigest.Compute(allWordforms) };
        var retained = NewRetained("old") with
        {
            Selection = allWordforms,
            Members = [new RetainedInvocationMember("Coverage", "old-parse"),
                new RetainedInvocationMember("Correctness", "old-timing")],
        };
        var invocations = new RetainedInvocationRepository(database);
        invocations.Record(retained, [
            NewAssessment("old-parse", "Coverage", "old") with { SavedUtc = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("O") },
            NewAssessment("old-timing", "Correctness", "old") with { SavedUtc = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("O") },
        ]);
        var assessments = new AssessmentRepository(database);
        assessments.Record(NewAssessment("new-parse", "Coverage", "new-parse") with
            { SavedUtc = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O") });
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(0, AssessmentRetention.SweepStandalone(connection, transaction, lease, 1, []));
            transaction.Commit();
        }
        Assert.Equal(2, invocations.Get("old").Members.Count);

        assessments.Record(NewAssessment("new-timing", "Correctness", "new-timing") with
            { SavedUtc = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O") });
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(2, AssessmentRetention.SweepStandalone(connection, transaction, lease, 1, []));
            transaction.Commit();
        }
        Assert.Throws<KeyNotFoundException>(() => invocations.Get("old"));
        Assert.NotNull(assessments.Get("new-parse"));
        Assert.NotNull(assessments.Get("new-timing"));
    }

    [Fact]
    public void StandaloneSweepRetainsAllCurrentRevisionPastedWordsRunsIncludingCompacted()
    {
        using var database = OpenDatabase("retain-pasted-current.fwdata");
        var baseline = NewBaseline('c');
        var invocations = new RetainedInvocationRepository(database);
        var assessments = new AssessmentRepository(database);

        // First run has 20 pasted words (>= 16 triggers compact JSON storage where PastedWords is cleared).
        var firstWords = Enumerable.Range(0, 20).Select(i => $"word{i:D2}").OrderBy(w => w, StringComparer.Ordinal).ToArray();
        var firstDescriptor = PastedWordsDescriptor(firstWords);
        var firstRun = NewRetained("paste-first", baseline) with
        {
            Selection = firstDescriptor,
            Members = [new RetainedInvocationMember("Coverage", "paste-first-cov")],
        };
        invocations.Record(firstRun, [
            NewWordsAssessment("paste-first-cov", "Coverage", "paste-first", firstWords, baseline,
                DateTimeOffset.UtcNow.AddMinutes(-5))
        ]);

        // Second small follow-up pasted-words run on the same current revision.
        var secondWords = new[] { "zebra", "alpha" }.OrderBy(w => w, StringComparer.Ordinal).ToArray();
        var secondDescriptor = PastedWordsDescriptor(secondWords);
        var secondRun = NewRetained("paste-second", baseline) with
        {
            Selection = secondDescriptor,
            Members = [new RetainedInvocationMember("Coverage", "paste-second-cov")],
        };
        invocations.Record(secondRun, [
            NewWordsAssessment("paste-second-cov", "Coverage", "paste-second", secondWords, baseline,
                DateTimeOffset.UtcNow.AddMinutes(-1))
        ]);

        // Third tiny follow-up pasted-words run on the same revision must keep all earlier ones.
        var thirdRun = NewRetained("paste-third", baseline) with
        {
            Selection = PastedWordsDescriptor(["extra"]),
            Members = [new RetainedInvocationMember("Coverage", "paste-third-cov")],
        };
        invocations.Record(thirdRun, [
            NewWordsAssessment("paste-third-cov", "Coverage", "paste-third", ["extra"], baseline,
                DateTimeOffset.UtcNow)
        ]);

        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(0, AssessmentRetention.SweepStandalone(connection, transaction, lease, 1, []));
            transaction.Commit();
        }

        Assert.NotNull(assessments.Get("paste-first-cov"));
        Assert.NotNull(assessments.Get("paste-second-cov"));
        Assert.NotNull(assessments.Get("paste-third-cov"));
    }

    [Fact]
    public void StandaloneSweepStillPrunesNonPastedAndPriorRevisionPastedWordsRuns()
    {
        using var database = OpenDatabase("prune-non-pasted-and-prior.fwdata");
        var oldBaseline = new BaselineToken(
            "project", "sha256:" + new string('1', 64), "projection-1", "2020-01-01T00:00:00Z",
            "sha256:" + new string('1', 64));
        var currentBaseline = new BaselineToken(
            "project", "sha256:" + new string('2', 64), "projection-1", "2026-01-02T00:00:00Z",
            "sha256:" + new string('2', 64));
        using (var seed = database.OpenConnection())
        using (var cmd = seed.CreateCommand())
        {
            var rootDir = Path.Combine(_root, "b-cur");
            cmd.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion,
                    CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ('project', 'project', $sem, 'projection-1', '2026-01-02T00:00:00Z', $bundle, $rootDir, $fwData,
                    '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
                """;
            cmd.Parameters.AddWithValue("$sem", currentBaseline.SemanticSnapshotDigest);
            cmd.Parameters.AddWithValue("$bundle", currentBaseline.BundleDigest);
            cmd.Parameters.AddWithValue("$rootDir", rootDir);
            cmd.Parameters.AddWithValue("$fwData", Path.Combine(rootDir, "project.fwdata"));
            cmd.ExecuteNonQuery();
        }

        var invocations = new RetainedInvocationRepository(database);
        var assessments = new AssessmentRepository(database);

        // Prior-revision pasted-words run (narrower than current) should still be pruned.
        var oldWords = new[] { "old1", "old2" };
        invocations.Record(NewRetained("old-paste", oldBaseline) with
        {
            Selection = PastedWordsDescriptor(oldWords),
            Members = [new RetainedInvocationMember("Coverage", "old-paste-cov")],
        }, [NewWordsAssessment("old-paste-cov", "Coverage", "old-paste", oldWords, oldBaseline,
            DateTimeOffset.UtcNow.AddMinutes(-20))]);

        // Current-revision pasted-words run (kept).
        var pastedWords = new[] { "cur1" };
        invocations.Record(NewRetained("cur-paste", currentBaseline) with
        {
            Selection = PastedWordsDescriptor(pastedWords),
            Members = [new RetainedInvocationMember("Coverage", "cur-paste-cov")],
        }, [NewWordsAssessment("cur-paste-cov", "Coverage", "cur-paste", pastedWords, currentBaseline,
            DateTimeOffset.UtcNow.AddMinutes(-10))]);

        // Two current-revision all-wordforms runs: older smaller one is pruned; newer wider one is kept.
        var smallAll = new[] { "a", "b" };
        var wideAll = new[] { "a", "b", "c", "d" };
        var smallAllDesc = new SelectionDescriptor([], [], true, false, null, null,
            smallAll, Selection.Create("project", smallAll).Sha256, [new("all-wordforms", 2)]);
        smallAllDesc = smallAllDesc with { DescriptorSha256 = SelectionDescriptorDigest.Compute(smallAllDesc) };
        var wideAllDesc = new SelectionDescriptor([], [], true, false, null, null,
            wideAll, Selection.Create("project", wideAll).Sha256, [new("all-wordforms", 4)]);
        wideAllDesc = wideAllDesc with { DescriptorSha256 = SelectionDescriptorDigest.Compute(wideAllDesc) };

        invocations.Record(NewRetained("cur-all-small", currentBaseline) with
        {
            Selection = smallAllDesc,
            Members = [new RetainedInvocationMember("Coverage", "cur-all-small-cov")],
        }, [NewWordsAssessment("cur-all-small-cov", "Coverage", "cur-all-small", smallAll, currentBaseline,
            DateTimeOffset.UtcNow.AddMinutes(-5))]);
        invocations.Record(NewRetained("cur-all-wide", currentBaseline) with
        {
            Selection = wideAllDesc,
            Members = [new RetainedInvocationMember("Coverage", "cur-all-wide-cov")],
        }, [NewWordsAssessment("cur-all-wide-cov", "Coverage", "cur-all-wide", wideAll, currentBaseline,
            DateTimeOffset.UtcNow.AddMinutes(-1))]);

        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(2, AssessmentRetention.SweepStandalone(connection, transaction, lease, 1, []));
            transaction.Commit();
        }

        Assert.Throws<KeyNotFoundException>(() => assessments.Get("old-paste-cov"));
        Assert.Throws<KeyNotFoundException>(() => assessments.Get("cur-all-small-cov"));
        Assert.NotNull(assessments.Get("cur-paste-cov"));
        Assert.NotNull(assessments.Get("cur-all-wide-cov"));
    }

    [Fact]
    public void StandaloneSweepStillPrunesUnprotectedTrialBeforeRuns()
    {
        using var database = OpenDatabase("prune-trial-before.fwdata");
        var baseline = new BaselineToken(
            "project", "sha256:" + new string('3', 64), "projection-1", "2026-01-02T00:00:00Z",
            "sha256:" + new string('3', 64));
        using (var seed = database.OpenConnection())
        using (var cmd = seed.CreateCommand())
        {
            var rootDir = Path.Combine(_root, "b-tb");
            cmd.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion,
                    CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ('project', 'project', $sem, 'projection-1', '2026-01-02T00:00:00Z', $bundle, $rootDir, $fwData,
                    '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
                """;
            cmd.Parameters.AddWithValue("$sem", baseline.SemanticSnapshotDigest);
            cmd.Parameters.AddWithValue("$bundle", baseline.BundleDigest);
            cmd.Parameters.AddWithValue("$rootDir", rootDir);
            cmd.Parameters.AddWithValue("$fwData", Path.Combine(rootDir, "project.fwdata"));
            cmd.ExecuteNonQuery();
        }

        var invocations = new RetainedInvocationRepository(database);
        var assessments = new AssessmentRepository(database);

        var trialBeforeWords = new[] { "before-only" };
        var trialBefore = NewWordsAssessment("tb-old-cov", "Coverage", "tb-old", trialBeforeWords, baseline,
            DateTimeOffset.UtcNow.AddMinutes(-10)) with
        {
            Subject = new AssessmentSubject.Words(
                Selection.Create(AssessmentRetention.TrialBeforeSelection, trialBeforeWords), "none", "1"),
        };
        invocations.Record(NewRetained("tb-old", baseline) with
        {
            Selection = PastedWordsDescriptor(trialBeforeWords),
            Members = [new RetainedInvocationMember("Coverage", "tb-old-cov")],
        }, [trialBefore]);

        var userPasteWords = new[] { "user-paste" };
        invocations.Record(NewRetained("user-paste", baseline) with
        {
            Selection = PastedWordsDescriptor(userPasteWords),
            Members = [new RetainedInvocationMember("Coverage", "user-paste-cov")],
        }, [NewWordsAssessment("user-paste-cov", "Coverage", "user-paste", userPasteWords, baseline,
            DateTimeOffset.UtcNow.AddMinutes(-5))]);

        var newerWords = new[] { "newer-a", "newer-b" };
        var newer = NewWordsAssessment("tb-new-cov", "Coverage", "tb-new", newerWords, baseline,
            DateTimeOffset.UtcNow.AddMinutes(-1)) with
        {
            Subject = new AssessmentSubject.Words(
                Selection.Create(AssessmentRetention.TrialBeforeSelection, newerWords), "none", "1"),
        };
        invocations.Record(NewRetained("tb-new", baseline) with
        {
            Selection = PastedWordsDescriptor(newerWords),
            Members = [new RetainedInvocationMember("Coverage", "tb-new-cov")],
        }, [newer]);

        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(1, AssessmentRetention.SweepStandalone(connection, transaction, lease, 1, []));
            transaction.Commit();
        }

        Assert.Throws<KeyNotFoundException>(() => assessments.Get("tb-old-cov"));
        Assert.NotNull(assessments.Get("user-paste-cov"));
        Assert.NotNull(assessments.Get("tb-new-cov"));
    }

    [Theory]
    [InlineData("""{"TextIds":[],"PastedWords":[],"AllWordforms":false,"RetryFailed":false,"RetryWorkOver":null,"SourceCounts":[{"Source":"pasted-words","Count":50}]}""", true)]
    [InlineData("""{"textIds":[],"pastedWords":["a"],"allWordforms":false,"retryFailed":false,"retryWorkOver":null,"sourceCounts":[{"source":"pasted-words","count":1}]}""", true)]
    [InlineData("""{"TextIds":[],"PastedWords":["a"],"AllWordforms":true,"RetryFailed":false,"RetryWorkOver":null,"SourceCounts":[{"Source":"all-wordforms","Count":1},{"Source":"pasted-words","Count":1}]}""", false)]
    [InlineData("""{"TextIds":["00000000-0000-0000-0000-000000000001"],"PastedWords":["a"],"AllWordforms":false,"RetryFailed":false,"RetryWorkOver":null,"SourceCounts":[{"Source":"texts","Count":1},{"Source":"pasted-words","Count":1}]}""", false)]
    [InlineData("""{"TextIds":[],"PastedWords":["a"],"AllWordforms":false,"RetryFailed":true,"RetryWorkOver":null,"SourceCounts":[{"Source":"pasted-words","Count":1}]}""", false)]
    [InlineData("""{"TextIds":[],"PastedWords":["a"],"AllWordforms":false,"RetryFailed":false,"RetryWorkOver":100,"SourceCounts":[{"Source":"pasted-words","Count":1}]}""", false)]
    [InlineData("""{"TextIds":[],"PastedWords":[],"AllWordforms":false,"RetryFailed":false,"RetryWorkOver":null,"SourceCounts":[{"Source":"all-wordforms","Count":10}]}""", false)]
    public void IsPastedWordsOnlySelectionClassifiesDescriptorsCorrectly(string json, bool expected) =>
        Assert.Equal(expected, AssessmentRetention.IsPastedWordsOnlySelection(json));

    private static SelectionDescriptor PastedWordsDescriptor(IReadOnlyList<string> words)
    {
        var sorted = words.OrderBy(w => w, StringComparer.Ordinal).ToArray();
        var descriptor = new SelectionDescriptor(
            [], sorted, false, false, null, null,
            sorted, Selection.Create("project", sorted).Sha256, [new("pasted-words", sorted.Length)]);
        return descriptor with { DescriptorSha256 = SelectionDescriptorDigest.Compute(descriptor) };
    }

    private static NewAssessmentRecord NewWordsAssessment(
        string id, string kind, string invocationId, IReadOnlyList<string> words, BaselineToken baseline,
        DateTimeOffset savedUtc) =>
        new NewAssessmentRecord(
            AssessmentId: id,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "pangloss",
            Kind: kind,
            ScopeJson: "{\"words\":\"all\"}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("project", words), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(baseline),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:source",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(
                words.Select(w => new AssessedWord(w, "analysed", [])).ToArray(),
                new BatchInvocationEvidence(
                    invocationId, "source.fwdata", "sha256:source", "sha256:executable", "words.txt", "sha256:words",
                    "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 1000, 200000, 1)),
            SavedUtc: savedUtc.ToString("O"));

    private RetainedInvocationRecord NewRetained(string invocationId, BaselineToken? baseline = null) => new(
        invocationId, "different-inputs", baseline ?? NewBaseline('b'), "C:/managed/baseline-a",
        "C:/managed/baseline-a/project.fwdata", Utc("2020-01-01T00:00:00Z"),
        Utc("2020-01-01T00:01:00Z"), Utc("2020-01-01T00:02:00Z"),
        NewSelectionDescriptor([], ["word"], false, false, null, null), "pangloss",
        "{\"words\":\"all\"}", "sha256:scope", invocationId,
        [new RetainedInvocationMember("Coverage", invocationId + "-assessment")]);

    private static SelectionDescriptor NewSelectionDescriptor(
        IReadOnlyList<Guid> textIds, IReadOnlyList<string> pastedWords, bool allWordforms,
        bool retryFailed, string? retrySource, long? retryWorkOver)
    {
        var descriptor = new SelectionDescriptor(
            textIds, pastedWords, allWordforms, retryFailed, retrySource, retryWorkOver,
            ["word"], Selection.Create("project", ["word"]).Sha256, [new("pasted-words", 1)]);
        return descriptor with { DescriptorSha256 = SelectionDescriptorDigest.Compute(descriptor) };
    }

    private static NewAssessmentRecord NewAssessment(
        string id, string kind, string invocationId, BaselineToken? baseline = null) =>
        new NewAssessmentRecord(
            AssessmentId: id,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "pangloss",
            Kind: kind,
            ScopeJson: "{\"words\":\"all\"}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("project", ["word"]), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(baseline ?? NewBaseline('b')),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:source",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])],
                new BatchInvocationEvidence(
                    invocationId, "source.fwdata", "sha256:source", "sha256:executable", "words.txt", "sha256:words",
                    "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 1000, 200000, 1))
        );

    private static BaselineToken NewBaseline(char bundleMarker) => new(
        "project", "sha256:" + new string('a', 64), "projection-1", "2020-01-01T00:00:00Z",
        "sha256:" + new string(bundleMarker, 64));

    private MotifDatabase OpenDatabase(string fileName) => MotifDatabase.OpenOwned(
        Path.Combine(_root, Path.GetFileNameWithoutExtension(fileName) + ".motif.db"), Locator(fileName),
        MotifSchema.CurrentSchema, new Version(1, 0));

    private ProjectLocator Locator(string fileName) => new(Path.Combine(_root, fileName), "project");

    private static DateTimeOffset Utc(string value) => DateTimeOffset.ParseExact(
        value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
    }
}
