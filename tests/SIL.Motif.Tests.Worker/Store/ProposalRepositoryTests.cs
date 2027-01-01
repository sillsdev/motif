using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Store;

public sealed class ProposalRepositoryTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-proposals-");
    private readonly List<MotifDatabase> _openDatabases = [];

    public ProposalRepositoryTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("{\"IntentDigest\":\"sha256:same\"}", "sha256:same", true)]
    [InlineData("{\"IntentDigest\":\"sha256:same\"}", "sha256:changed", false)]
    [InlineData("{\"intentDigest\":\"sha256:same\"}", "sha256:same", false)]
    public void FinalizeKeepsOnlyEvidenceForTheSameContent(string anchorJson, string finalDigest, bool retained)
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "evidence.motif.db"),
            new ProjectLocator(Path.Combine(_root, "evidence.fwdata"), "evidence"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{}", TestActors.Person.Identity);
        repository.SetAnchor(id, anchorJson);

        repository.Finalize("working", finalDigest, "{}", "label");

        Assert.Equal(retained, repository.Get(id).AnchorJson is not null);
    }

    [Fact]
    public void ApplyDriftsOtherProposalsWithoutRemovingTheirReportsOrRevisions()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "drift.motif.db"),
            new ProjectLocator(Path.Combine(_root, "drift.fwdata"), "drift"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var applied = CanonicalId.Mint("proposal/");
        var other = CanonicalId.Mint("proposal/");
        var digest = "sha256:" + new string('a', 64);
        foreach (var id in new[] { applied, other })
        {
            repository.SaveRevision(new ProposalRevisionRecord(id, digest, "{}", "proposed", null, null, "{}"), TestActors.Person.Identity);
            repository.SetAnchor(id, "{}");
        }
        var reports = new ReportRepository(database);
        reports.Save(new ReportRecord("evidence", other, null, "{}", "{}"));

        repository.RecordAppliedReceipt(ReceiptFor(applied, digest));

        Assert.Null(repository.Get(other).AnchorJson);
        Assert.NotNull(repository.Get(applied).AnchorJson);
        Assert.Equal(digest, repository.Get(other).IntentDigest);
        Assert.NotNull(reports.Get("evidence"));
    }

    [Fact]
    public void ExistingReceiptCannotMarkAChangedRevisionApplied()
    {
        var project = new ProjectLocator(Path.Combine(_root, "receipt.fwdata"), "receipt");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "receipt.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        var firstDigest = "sha256:" + new string('a', 64);
        var secondDigest = "sha256:" + new string('b', 64);
        repository.SaveRevision(new ProposalRevisionRecord(id, firstDigest, "{}", "proposed", null, null, null), TestActors.Person.Identity);
        repository.RecordAppliedReceipt(ReceiptFor(id, firstDigest));
        repository.SaveRevision(new ProposalRevisionRecord(id, secondDigest, "{\"amended\":true}",
            "proposed", null, null, null), TestActors.Person.Identity);

        Assert.Throws<InvalidDataException>(() =>
            repository.RecordAppliedReceipt(ReceiptFor(id, secondDigest)));
        Assert.Equal("proposed", repository.Get(id).Status);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT IntentDigest FROM Receipts WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", id.Value);
        Assert.Equal(firstDigest, command.ExecuteScalar());
    }

    // A deferred read that loses the race to another commit cannot upgrade, and SQLite reports BUSY at once.
    [Fact]
    public void ARecordedReceiptRidesOutAWriterThatHoldsTheStoreBriefly()
    {
        var project = new ProjectLocator(Path.Combine(_root, "transient.fwdata"), "transient");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "transient.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        var digest = "sha256:" + new string('a', 64);
        repository.SaveRevision(new ProposalRevisionRecord(id, digest, "{}", "proposed", null, null, null), TestActors.Person.Identity);

        using var holder = database.OpenConnection();
        using var held = holder.BeginTransaction(deferred: false);
        using (var touch = holder.CreateCommand())
        {
            touch.Transaction = held;
            touch.CommandText = "UPDATE ProgressState SET PendingReceiptId = PendingReceiptId WHERE Id = 1;";
            touch.ExecuteNonQuery();
        }
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var attempts = 0;
        var retryingRepository = new ProposalRepository(database)
        {
            RetryTime = clock,
            RetryPause = pause =>
            {
                clock.Advance(pause);
                held.Commit();
            },
            AttemptStarted = attempt => attempts = attempt,
        };
        using (TestPoints.ShortBusyTimeout.Set(database.FullPath))
            retryingRepository.RecordAppliedReceipt(ReceiptFor(id, digest));

        Assert.True(attempts >= 2, $"expected a busy retry before commit, saw {attempts} attempt(s)");
        Assert.Equal("applied", repository.Get(id).Status);
    }

    [Fact]
    public void AFailedTidyingAfterTheCommitLeavesTheReceiptRecordedAndIsReported()
    {
        var project = new ProjectLocator(Path.Combine(_root, "cleanup.fwdata"), "cleanup");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "cleanup.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var digest = "sha256:" + new string('a', 64);
        Exception? reported = null;
        var repository = new ProposalRepository(database)
        {
            CleanupStep = _ => throw new IOException("tidy failed"),
            CleanupFailed = exception => reported = exception,
        };
        repository.SaveRevision(new ProposalRevisionRecord(id, digest, "{}", "proposed", null, null, null), TestActors.Person.Identity);

        repository.RecordAppliedReceipt(ReceiptFor(id, digest));

        Assert.Equal("applied", repository.Get(id).Status);
        Assert.IsType<IOException>(reported);
    }

    [Theory]
    [InlineData(2500, 200, true)]
    [InlineData(100, 200, false)]
    public void ARetryStartsOnlyWhenItsOwnBusyWaitFitsInTheBudget(int budgetMilliseconds, int allowanceMilliseconds,
        bool retries)
    {
        var project = new ProjectLocator(Path.Combine(_root, "rule.fwdata"), "rule");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "rule.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var digest = "sha256:" + new string('a', 64);
        var time = new SteppedClock(DateTimeOffset.UnixEpoch);
        var allowance = TimeSpan.FromMilliseconds(allowanceMilliseconds);
        var attempts = 0;
        var repository = new ProposalRepository(database)
        {
            ReceiptBusyBudget = TimeSpan.FromMilliseconds(budgetMilliseconds),
            ReceiptAttemptAllowance = allowance,
            RetryTime = time,
            RetryPause = time.Advance,
            // The lock below is real; the fake clock charges each attempt its whole allowance when it starts.
            AttemptStarted = attempt =>
            {
                attempts = attempt;
                time.Advance(allowance);
            },
        };
        repository.SaveRevision(new ProposalRevisionRecord(id, digest, "{}", "proposed", null, null, null), TestActors.Person.Identity);
        using var holder = database.OpenConnection();
        using var held = holder.BeginTransaction(deferred: false);
        using (var touch = holder.CreateCommand())
        {
            touch.Transaction = held;
            touch.CommandText = "UPDATE ProgressState SET PendingReceiptId = PendingReceiptId WHERE Id = 1;";
            touch.ExecuteNonQuery();
        }
        IDisposable? scope = null;
        try
        {
            scope = TestPoints.ShortBusyTimeout.Set(database.FullPath);
            Assert.Throws<SqliteException>(() => repository.RecordAppliedReceipt(ReceiptFor(id, digest)));
        }
        finally { scope?.Dispose(); }
        held.Rollback();

        Assert.Equal(retries, attempts > 1);
        Assert.Equal(retries ? 4 : 1, attempts);
        Assert.True((time.GetUtcNow() - DateTimeOffset.UnixEpoch) < TimeSpan.FromMilliseconds(budgetMilliseconds + 3000));
    }

    [Fact]
    public void ARecordedReceiptStillFailsBusyWhenTheWriterOutlastsTheRetryBudget()
    {
        var project = new ProjectLocator(Path.Combine(_root, "persistent.fwdata"), "persistent");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "persistent.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database)
        {
            ReceiptBusyBudget = TimeSpan.FromMilliseconds(900),
            ReceiptAttemptAllowance = TimeSpan.FromMilliseconds(200),
        };
        var digest = "sha256:" + new string('a', 64);
        repository.SaveRevision(new ProposalRevisionRecord(id, digest, "{}", "proposed", null, null, null), TestActors.Person.Identity);

        using var holder = database.OpenConnection();
        using var held = holder.BeginTransaction(deferred: false);
        using (var touch = holder.CreateCommand())
        {
            touch.Transaction = held;
            touch.CommandText = "UPDATE ProgressState SET PendingReceiptId = PendingReceiptId WHERE Id = 1;";
            touch.ExecuteNonQuery();
        }
        IDisposable? scope = null;
        try
        {
            scope = TestPoints.ShortBusyTimeout.Set(database.FullPath);
            var failure = Assert.Throws<SqliteException>(() => repository.RecordAppliedReceipt(ReceiptFor(id, digest)));
            Assert.Equal(5, failure.SqliteErrorCode);
        }
        finally
        {
            scope?.Dispose();
        }
        held.Rollback();

        Assert.Equal("proposed", repository.Get(id).Status);
    }

    private static string Scalar(MotifDatabase database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private static Receipt ReceiptFor(CanonicalId id, string digest) => new(id, digest, false,
        "baseline", "applied", Array.Empty<ExpectedEffect>(), "sha256:effect",
        new AppliedLogEntry(id.ToGuid(), 1, "2026-09-25T00:00:00Z", "tester", digest[7..], "test",
            SIL.Motif.Contract.Requests.ApplyModes.Unknown));

    [Fact]
    public void SavesRevisionDecisionAndListsCurrentProposal()
    {
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(
            Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        var revision = new ProposalRevisionRecord(
            id, "sha256:abc", "{\"proposalId\":\"" + id.Value + "\"}",
            "proposed", "label", "comment", null);

        repository.SaveRevision(revision, TestActors.Person.Identity);

        var result = repository.Get(id);
        Assert.NotNull(result);
        Assert.Equal(revision.ProposalJson, result!.ProposalJson);
        Assert.Equal("proposed", result.Status);
        Assert.Single(repository.List(new ProposalListFilter()));
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    [InlineData("deferred")]
    [InlineData("superseded")]
    public void SetStatusNeverMovesAnAppliedProposal(string target)
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "final.motif.db"),
            new ProjectLocator(Path.Combine(_root, "final.fwdata"), "final"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.SaveRevision(new ProposalRevisionRecord(
            id, "sha256:final", "{\"proposalId\":\"" + id.Value + "\"}", "proposed", null, null, null), TestActors.Person.Identity);
        repository.SetStatus(id, "applied", supersededBy: null);

        var outcome = repository.Transition(id, new[] { "proposed", "deferred" }, target, supersededBy: "other");

        Assert.False(outcome.Moved);
        Assert.Equal("applied", outcome.Status);
        Assert.Equal("applied", repository.GetForTransition(id).Status);
    }

    [Fact]
    public void TransitionMovesAProposalInAnAllowedStatusAndRecordsTheReplacement()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "move.motif.db"),
            new ProjectLocator(Path.Combine(_root, "move.fwdata"), "move"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.SaveRevision(new ProposalRevisionRecord(
            id, "sha256:move", "{\"proposalId\":\"" + id.Value + "\"}", "proposed", null, null, null), TestActors.Person.Identity);

        var outcome = repository.Transition(id, new[] { "proposed" }, "superseded", supersededBy: "other");

        Assert.True(outcome.Moved);
        var record = repository.GetForTransition(id);
        Assert.Equal("superseded", record.Status);
        Assert.Equal("other", record.SupersededBy);
    }

    [Fact]
    public void RejectsConflictingRevisionAndFiltersArchivedHistory()
    {
        var project = new ProjectLocator(Path.Combine(_root, "history.fwdata"), "history");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "history.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        repository.SaveRevision(new ProposalRevisionRecord(id, "sha256:first", "{\"proposalId\":\"" + id.Value + "\"}", "proposed", null, null, null), TestActors.Person.Identity);
        Assert.Throws<InvalidDataException>(() => repository.SaveRevision(new ProposalRevisionRecord(
            id, "sha256:first", "{\"proposalId\":\"different\"}", "proposed", null, null, null), TestActors.Person.Identity));
        repository.SetStatus(id, "deferred", supersededBy: null);
        Assert.Empty(repository.List(new ProposalListFilter("proposed")));
        Assert.Single(repository.List(new ProposalListFilter("deferred")));
        Assert.Throws<KeyNotFoundException>(() => repository.Get(CanonicalId.Mint("proposal/")));
    }

    [Fact]
    public void ReportRepositoryPreservesEvidenceBinding()
    {
        var project = new ProjectLocator(Path.Combine(_root, "reports.fwdata"), "reports");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "reports.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        repository.SaveRevision(new ProposalRevisionRecord(id, "sha256:report", "{\"proposalId\":\"" + id.Value + "\"}", "proposed", null, null, null), TestActors.Person.Identity);
        var reports = new ReportRepository(database);
        reports.Save(new ReportRecord("r1", id, null, "{ \"finding\": \"é\" }", "{\"intentDigest\":\"sha256:report\"}"));
        var result = reports.Get("r1");
        Assert.Equal(id, result!.ProposalId);
        Assert.Equal("{\"intentDigest\":\"sha256:report\"}", result.EvidenceJson);
    }

    [Fact]
    public void RejectsInvalidUtf8WhenReadingExactProposalBytes()
    {
        var project = new ProjectLocator(Path.Combine(_root, "utf8.fwdata"), "utf8");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "utf8.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        repository.SaveRevision(new ProposalRevisionRecord(
            id, "sha256:invalid", "{\"proposalId\":\"" + id.Value + "\"}", "proposed", null, null, null,
            ProposalJsonBytes: [0xC3, 0x28]), TestActors.Person.Identity);
        Assert.Throws<InvalidDataException>(() => repository.Get(id));
    }

    [Fact]
    public void RejectsTextProposalJsonCorruptionAsInvalidData()
    {
        var project = new ProjectLocator(Path.Combine(_root, "text-corrupt.fwdata"), "text-corrupt");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "text-corrupt.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(database);
        repository.SaveRevision(new ProposalRevisionRecord(id, "sha256:text", "{\"proposalId\":\"" + id.Value + "\"}",
            "proposed", null, null, null), TestActors.Person.Identity);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ProposalRevisions SET ProposalJson = CAST($json AS TEXT);";
            command.Parameters.AddWithValue("$json", "text corruption");
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => repository.Get(id));
    }

    [Fact]
    public void CreateDraftThenGetDraftRoundTripsAndRejectsADuplicateName()
    {
        var project = new ProjectLocator(Path.Combine(_root, "draft.fwdata"), "draft");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "draft.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"label\":\"in progress\"}", TestActors.Person.Identity);

        var draft = repository.GetDraft("working");
        Assert.Equal(id, draft.ProposalId);
        Assert.Equal("working", draft.DraftName);
        Assert.Null(draft.IntentDigest);
        Assert.Equal("{\"label\":\"in progress\"}", draft.ProposalJson);
        Assert.Equal("draft", draft.Status);

        Assert.Throws<InvalidOperationException>(
            () => repository.CreateDraft("working", CanonicalId.Mint("proposal/"), "{}", TestActors.Person.Identity));
    }

    [Fact]
    public void GetResolvesAnUncommittedDraftByProposalIdWithANullIntentDigest()
    {
        var project = new ProjectLocator(Path.Combine(_root, "draft-by-id.fwdata"), "draft-by-id");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "draft-by-id.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"label\":\"in progress\"}", TestActors.Person.Identity);

        var result = repository.Get(id);

        Assert.Equal(id, result.ProposalId);
        Assert.Equal("working", result.DraftName);
        Assert.Null(result.IntentDigest);
        Assert.Equal("{\"label\":\"in progress\"}", result.ProposalJson);
        Assert.Equal("draft", result.Status);
    }

    [Fact]
    public void TheRationaleRoundTripsWithItsDigestAndTimeAndTheOldNoteColumnsAreGone()
    {
        var project = new ProjectLocator(Path.Combine(_root, "texts.fwdata"), "texts");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "texts.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"draft\":true}", TestActors.Person.Identity);
        repository.Finalize("working", "sha256:one", "{\"proposalId\":\"" + id.Value + "\"}", "a label");

        Assert.True(repository.SetRationale(id, "built because"));

        var record = repository.Get(id);
        Assert.Equal("built because", record.Rationale);
        Assert.Equal("sha256:one", record.RationaleIntentDigest);
        Assert.NotNull(record.RationaleUpdatedUtc);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('Proposals');";
        var columns = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) columns.Add(reader.GetString(0));
        Assert.Contains("Rationale", columns);
        Assert.DoesNotContain(columns, column => column.StartsWith("Note", StringComparison.Ordinal) ||
            column.Contains("Author", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ARefusedMoveAfterFinalizeLeavesTheDraftAsItWasAndSavesNoComment()
    {
        var project = new ProjectLocator(Path.Combine(_root, "texts.fwdata"), "texts");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "texts.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"draft\":true}", TestActors.Person.Identity);

        var refused = repository.Finalize("working", "sha256:one", "{\"proposalId\":\"" + id.Value + "\"}", "a label",
            null, new FinalizeMove(["applied"], "rejected", "Not wanted."));

        Assert.Equal(DraftFinalizationResult.MoveRefused, refused);
        var record = repository.Get(id);
        Assert.Equal("working", record.DraftName);
        Assert.Null(record.IntentDigest);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM ProposalComments), (SELECT COUNT(*) FROM ProposalRevisions);";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));

        var moved = repository.Finalize("working", "sha256:one", "{\"proposalId\":\"" + id.Value + "\"}", "a label",
            null, new FinalizeMove(["proposed"], "rejected", "Not wanted."));
        Assert.Equal(DraftFinalizationResult.Finalized, moved);
        Assert.Equal("rejected", repository.Get(id).Status);
    }

    [Fact]
    public void FinalizeIsAtomicSettingRevisionDigestAndClearingTheDraftNameTogether()
    {
        var project = new ProjectLocator(Path.Combine(_root, "finalize.fwdata"), "finalize");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "finalize.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"draft\":true}", TestActors.Person.Identity);
        Assert.True(repository.SetRationale(id, "a rationale"));

        repository.Finalize("working", "sha256:first", "{\"proposalId\":\"" + id.Value + "\"}", "a label");

        var committed = repository.Get(id);
        Assert.Equal("sha256:first", committed.IntentDigest);
        Assert.Equal("proposed", committed.Status);
        Assert.Equal("a label", committed.Label);
        Assert.Equal("a rationale", committed.Rationale);
        Assert.Equal("sha256:first", committed.RationaleIntentDigest);
        Assert.NotNull(committed.RationaleUpdatedUtc);
        Assert.Null(committed.DraftName);
        Assert.Throws<KeyNotFoundException>(() => repository.GetDraft("working"));
    }

    [Fact]
    public void FinalizeRejectsAChangedDraftWithoutChangingItsRows()
    {
        var project = new ProjectLocator(Path.Combine(_root, "finalize-stale.fwdata"), "finalize-stale");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "finalize-stale.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        const string draftJson = "{\"draft\":true}";
        repository.CreateDraft("working", id, draftJson, TestActors.Person.Identity);

        var result = repository.Finalize("working", "sha256:stale", "{}", "a label",
            expectedDraftRevision: "sha256:stale");

        Assert.Equal(DraftFinalizationResult.DraftChanged, result);
        var draft = repository.GetDraft("working");
        Assert.Equal(draftJson, draft.ProposalJson);
        Assert.Equal("draft", draft.Status);
        Assert.Null(draft.IntentDigest);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ProposalRevisions WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", id.Value);
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void FinalizeSucceedsWhenTheExpectedDraftRevisionMatches()
    {
        var project = new ProjectLocator(Path.Combine(_root, "finalize-matching.fwdata"), "finalize-matching");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "finalize-matching.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        const string draftJson = "{\"draft\":true}";
        repository.CreateDraft("working", id, draftJson, TestActors.Person.Identity);

        var result = repository.Finalize("working", "sha256:first", "{\"proposalId\":\"" + id.Value + "\"}",
            "a label", expectedDraftRevision: DraftRevision.Compute(draftJson));

        Assert.Equal(DraftFinalizationResult.Finalized, result);
        Assert.Equal("proposed", repository.Get(id).Status);
        Assert.Throws<KeyNotFoundException>(() => repository.GetDraft("working"));
    }

    [Fact]
    public void FinalizeRollsBackTheNewRevisionWhenUpdatingTheProposalFails()
    {
        var project = new ProjectLocator(Path.Combine(_root, "finalize-rollback.fwdata"), "finalize-rollback");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "finalize-rollback.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"draft\":true}", TestActors.Person.Identity);

        // Fail after the new revision is inserted to prove Finalize keeps both writes atomic.
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER RejectProposalFinalize
                BEFORE UPDATE ON Proposals
                BEGIN
                    SELECT RAISE(ABORT, 'injected finalize update failure');
                END;
                """;
            command.ExecuteNonQuery();
        }

        Assert.ThrowsAny<SqliteException>(
            () => repository.Finalize("working", "sha256:new-digest", "{\"different\":true}", "a label"));

        var draft = repository.GetDraft("working");
        Assert.Equal("{\"draft\":true}", draft.ProposalJson);
        Assert.Null(draft.IntentDigest);
        Assert.Equal("draft", draft.Status);
        using var check = database.OpenConnection();
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM ProposalRevisions WHERE ProposalId = $id;";
        count.Parameters.AddWithValue("$id", id.Value);
        Assert.Equal(0L, count.ExecuteScalar());
    }

    [Fact]
    public void ListIncludesDraftsMarkedByDraftNameAlongsideCommittedProposals()
    {
        var project = new ProjectLocator(Path.Combine(_root, "list.fwdata"), "list");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "list.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var committedId = CanonicalId.Mint("proposal/");
        repository.SaveRevision(new ProposalRevisionRecord(
            committedId, "sha256:committed", "{\"proposalId\":\"" + committedId.Value + "\"}", "proposed", null, null, null), TestActors.Person.Identity);
        var draftId = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", draftId, "{\"draft\":true}", TestActors.Person.Identity);

        var all = repository.List(new ProposalListFilter());
        Assert.Equal(2, all.Count);
        var draftRecord = Assert.Single(all, p => p.ProposalId == draftId);
        Assert.Equal("working", draftRecord.DraftName);
        Assert.Null(draftRecord.IntentDigest);
        var committedRecord = Assert.Single(all, p => p.ProposalId == committedId);
        Assert.Null(committedRecord.DraftName);
        Assert.Equal("sha256:committed", committedRecord.IntentDigest);

        var onlyDrafts = repository.ListDrafts();
        Assert.Single(onlyDrafts);
        Assert.Equal(draftId, onlyDrafts[0].ProposalId);
    }

    [Fact]
    public void DiscardDraftRemovesANeverFinalizedDraftAndFreesItsNameImmediately()
    {
        var project = new ProjectLocator(Path.Combine(_root, "discard.fwdata"), "discard");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "discard.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.CreateDraft("working", id, "{\"draft\":true}", TestActors.Person.Identity);

        repository.DiscardDraft("working");

        Assert.Throws<KeyNotFoundException>(() => repository.GetDraft("working"));
        Assert.False(repository.DraftNameExists("working"));
        // The name is free again, not merely absent from a listing: a fresh CreateDraft must succeed.
        repository.CreateDraft("working", CanonicalId.Mint("proposal/"), "{\"draft\":true}", TestActors.Person.Identity);
        Assert.True(repository.DraftNameExists("working"));
    }

    [Fact]
    public void DiscardDraftRevertsADraftReopenedFromAFinalizedProposalAndKeepsItsHistoryIntact()
    {
        var project = new ProjectLocator(Path.Combine(_root, "discard-reopened.fwdata"), "discard-reopened");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "discard-reopened.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.SaveRevision(new ProposalRevisionRecord(
            id, "sha256:committed", "{\"proposalId\":\"" + id.Value + "\"}", "proposed", null, null, null), TestActors.Person.Identity);
        repository.ReopenAsDraft(id, "reopened", "{\"draft\":true}");

        var wasReopened = repository.DiscardDraft("reopened");

        Assert.True(wasReopened);
        // The draft name is gone, and everything committed behind the Proposal is exactly as it was.
        Assert.False(repository.DraftNameExists("reopened"));
        var record = repository.Get(id);
        Assert.Equal("sha256:committed", record.IntentDigest);
        Assert.Equal("{\"proposalId\":\"" + id.Value + "\"}", record.ProposalJson);
        Assert.Null(record.DraftName);
        // The name is free again, not merely absent from a listing: a fresh CreateDraft must succeed.
        repository.CreateDraft("reopened", CanonicalId.Mint("proposal/"), "{\"draft\":true}", TestActors.Person.Identity);
        Assert.True(repository.DraftNameExists("reopened"));
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    public void DiscardingAReopenedClosedProposalLeavesItClosedAndArchived(string status)
    {
        var (repository, id) = ClosedProposal("closed-discard-" + status, status);

        repository.ReopenAsDraft(id, "reopened", "{\"draft\":true}");
        repository.DiscardDraft("reopened");

        var record = repository.Get(id);
        Assert.Equal(status, record.Status);
        Assert.NotNull(record.ArchivedUtc);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    public void FinalizingAReopenedClosedProposalOpensItAgain(string status)
    {
        var (repository, id) = ClosedProposal("closed-finalize-" + status, status);

        repository.ReopenAsDraft(id, "reopened", "{\"draft\":true}");
        Assert.Equal(status, repository.Get(id).Status);
        repository.Finalize("reopened", "sha256:amended", "{\"proposalId\":\"" + id.Value + "\",\"v\":2}", "label");

        var record = repository.Get(id);
        Assert.Equal("proposed", record.Status);
        Assert.Null(record.ArchivedUtc);
    }

    private (ProposalRepository Repository, CanonicalId Id) ClosedProposal(string name, string status)
    {
        var project = new ProjectLocator(Path.Combine(_root, name + ".fwdata"), name);
        var database = MotifDatabase.OpenOwned(Path.Combine(_root, name + ".motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _openDatabases.Add(database);
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        repository.SaveRevision(new ProposalRevisionRecord(
            id, "sha256:committed", "{\"proposalId\":\"" + id.Value + "\"}", status, null, null, null), TestActors.Person.Identity);
        return (repository, id);
    }

    [Fact]
    public void DiscardDraftOfAnUnknownNameThrowsKeyNotFound()
    {
        var project = new ProjectLocator(Path.Combine(_root, "discard-missing.fwdata"), "discard-missing");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "discard-missing.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);

        Assert.Throws<KeyNotFoundException>(() => repository.DiscardDraft("nope"));
    }

    [Fact]
    public void SaveRevisionWritesGzipBlobAndRoundTripsExactBytesAndIntentDigest()
    {
        var project = new ProjectLocator(Path.Combine(_root, "gzip-roundtrip.fwdata"), "gzip-roundtrip");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "gzip-roundtrip.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Mint("proposal/");
        var json = "{\n  \"contractVersions\": {},\n  \"proposalId\": \"" + id.Value +
            "\",\n  \"operations\": []\n}\n";
        byte[] rawBytes = [.. System.Text.Encoding.UTF8.Preamble, .. System.Text.Encoding.UTF8.GetBytes(json)];
        var parsed = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(json);
        var digest = SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(parsed);

        repository.SaveRevision(new ProposalRevisionRecord(
            id, digest, json, "proposed", "Label", "Rationale", null, ProposalJsonBytes: rawBytes),
            TestActors.Person.Identity);

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", id.Value);
            var stored = (byte[])command.ExecuteScalar()!;
            Assert.True(ProposalRevisionStorage.IsCompressed(stored));
        }

        var got = repository.Get(id);
        Assert.Equal(rawBytes, got.ProposalJsonBytes);
        Assert.Equal(json, got.ProposalJson);
        Assert.Equal(digest, got.IntentDigest);

        var (forList, content) = repository.GetForList(id);
        Assert.Equal(digest, forList.IntentDigest);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(json), content!.Value.ToArray());

        var (finalized, envelope) = repository.GetFinalized(id);
        Assert.Equal(rawBytes, finalized.ProposalJsonBytes);
        Assert.Equal(digest, SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(envelope));

        var revisionContent = repository.GetRevisionContent(id, digest);
        Assert.NotNull(revisionContent);
        Assert.Equal(digest, SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(revisionContent));
    }

    [Fact]
    public void MixedPlainAndCompressedRevisionsSupportSaveChecksAndListAppliedEntityIds()
    {
        var project = new ProjectLocator(Path.Combine(_root, "mixed.fwdata"), "mixed");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "mixed.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var appliedId = CanonicalId.Mint("proposal/");
        var openId = CanonicalId.Mint("proposal/");
        var entityPlain = CanonicalId.Mint().Value;
        var entityOldGzip = CanonicalId.Mint().Value;
        var entityBomGzip = CanonicalId.Mint().Value;
        var entityNested = CanonicalId.Mint().Value;
        var entityOpen = CanonicalId.Mint().Value;

        var plainJson = "{\"proposalId\":\"" + appliedId.Value + "\",\"operations\":[{\"entityId\":\"" + entityPlain +
            "\"},{\"entityId\":123},{\"entityId\":null},{\"payload\":{\"entityId\":\"" + entityNested + "\"}}]}";
        var plainBytes = System.Text.Encoding.UTF8.GetBytes(plainJson);
        var oldGzipBytes = ProposalRevisionStorage.Encode(System.Text.Encoding.UTF8.GetBytes(
            "{\"proposalId\":\"" + appliedId.Value + "\",\"operations\":[{\"entityId\":\"" + entityOldGzip + "\"}]}"));
        var bomGzipBytes = ProposalRevisionStorage.Encode(
            [.. System.Text.Encoding.UTF8.Preamble, .. System.Text.Encoding.UTF8.GetBytes(
                "{\"proposalId\":\"" + appliedId.Value + "\",\"operations\":[{\"entityId\":\"" + entityBomGzip + "\"}]}")]);
        var openBytes = ProposalRevisionStorage.Encode(System.Text.Encoding.UTF8.GetBytes(
            "{\"proposalId\":\"" + openId.Value + "\",\"operations\":[{\"entityId\":\"" + entityOpen + "\"}]}"));

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($applied, 'd-plain', 'applied');
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($open, 'd-open', 'proposed');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($applied, 'd-plain', $bPlain, '2026-12-01T00:00:00Z');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($applied, 'd-old', $bOld, '2026-12-01T00:01:00Z');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($applied, 'd-bom', $bBom, '2026-12-01T00:02:00Z');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($open, 'd-open', $bOpen, '2026-12-01T00:03:00Z');
                """;
            command.Parameters.AddWithValue("$applied", appliedId.Value);
            command.Parameters.AddWithValue("$open", openId.Value);
            command.Parameters.AddWithValue("$bPlain", plainBytes);
            command.Parameters.AddWithValue("$bOld", oldGzipBytes);
            command.Parameters.AddWithValue("$bBom", bomGzipBytes);
            command.Parameters.AddWithValue("$bOpen", openBytes);
            command.ExecuteNonQuery();
        }

        // SaveRevision compares decoded content against legacy plain-JSON rows.
        repository.SaveRevision(new ProposalRevisionRecord(
            appliedId, "d-plain", plainJson, "applied", null, null, null, ProposalJsonBytes: plainBytes),
            TestActors.Person.Identity);
        Assert.Throws<InvalidDataException>(() => repository.SaveRevision(new ProposalRevisionRecord(
            appliedId, "d-plain", plainJson + " ", "applied", null, null, null),
            TestActors.Person.Identity));

        var entityIds = repository.ListAppliedEntityIds();
        Assert.Contains(entityPlain, entityIds);
        Assert.Contains(entityOldGzip, entityIds);
        Assert.Contains(entityBomGzip, entityIds);
        Assert.DoesNotContain(entityNested, entityIds);
        Assert.DoesNotContain(entityOpen, entityIds);
    }

    [Fact]
    public void ListAppliedEntityIdsHandlesLargeMultiChunkGzipSiblingAfterNestedObjectAndMalformedJson()
    {
        var project = new ProjectLocator(Path.Combine(_root, "streaming-ids.fwdata"), "streaming-ids");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "streaming-ids.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new ProposalRepository(database);
        var appliedId = CanonicalId.Mint("proposal/");
        var entityAfterChunk = CanonicalId.Mint().Value;
        var entityAfterNested = CanonicalId.Mint().Value;
        var entityNested = CanonicalId.Mint().Value;
        var padding = new string('p', 80 * 1024);
        var largeJson = "{\"proposalId\":\"" + appliedId.Value + "\",\"operations\":[" +
            "{\"meta\":{\"x\":1,\"entityId\":\"" + entityNested + "\"},\"entityId\":\"" + entityAfterNested + "\"}," +
            "{\"pad\":\"" + padding + "\",\"entityId\":\"" + entityAfterChunk + "\"}]}";
        byte[] bomLargeBytes = [.. System.Text.Encoding.UTF8.Preamble, .. System.Text.Encoding.UTF8.GetBytes(largeJson)];
        var encodedLarge = ProposalRevisionStorage.Encode(bomLargeBytes);

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'd-large', 'applied');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($id, 'd-large', $bytes, '2026-12-01T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$id", appliedId.Value);
            command.Parameters.AddWithValue("$bytes", encodedLarge);
            command.ExecuteNonQuery();
        }

        var entityIds = repository.ListAppliedEntityIds();
        Assert.Contains(entityAfterNested, entityIds);
        Assert.Contains(entityAfterChunk, entityIds);
        Assert.DoesNotContain(entityNested, entityIds);

        var splitFound = new HashSet<string>(StringComparer.Ordinal);
        using (var oneByte = new OneByteReadStream(bomLargeBytes))
            ProposalRepository.ReadAppliedEntityIds(oneByte, splitFound);
        Assert.Contains(entityAfterNested, splitFound);
        Assert.Contains(entityAfterChunk, splitFound);
        Assert.DoesNotContain(entityNested, splitFound);

        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc)
                VALUES ($id, 'd-bad', $bytes, '2026-12-01T00:01:00Z');
                """;
            command.Parameters.AddWithValue("$id", appliedId.Value);
            command.Parameters.AddWithValue("$bytes", ProposalRevisionStorage.Encode(System.Text.Encoding.UTF8.GetBytes("{not json")));
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => repository.ListAppliedEntityIds());
    }

    private sealed class OneByteReadStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= data.Length || count == 0) return 0;
            buffer[offset] = data[_offset++];
            return 1;
        }
    }

    public void Dispose()
    {
        // Windows cannot delete a SQLite file that a connection still holds open.
        foreach (var database in _openDatabases) database.Dispose();
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
    }
}
