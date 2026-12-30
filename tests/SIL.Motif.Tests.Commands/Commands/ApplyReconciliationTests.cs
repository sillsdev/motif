using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.LCModel;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyReconciliationTests(
    PristineProjectFixture pristine,
    ApplyReconciliationTests.SharedApplyFixture shared)
    : IClassFixture<ApplyReconciliationTests.SharedApplyFixture>
{
    public sealed class SharedApplyFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-apply-reconciliation-shared-");
        private readonly string _singleWorkDir;
        private readonly string _singleSnapshotDir;
        private readonly string _twoWorkDir;
        private readonly string _twoSnapshotDir;
        private (string ProposalId, string Gloss)? _single;
        private (string First, string Second)? _two;

        public SharedApplyFixture()
        {
            _singleWorkDir = Path.Combine(_root, "single-work");
            _singleSnapshotDir = Path.Combine(_root, "single-snapshot");
            _twoWorkDir = Path.Combine(_root, "two-work");
            _twoSnapshotDir = Path.Combine(_root, "two-snapshot");
        }

        internal (string ProjectPath, string ProposalId, string Gloss) RestoreSingleMeasured(PristineProjectFixture pristine)
        {
            if (_single is null)
            {
                var projectPath = SeedWorkDirectory(pristine, _singleWorkDir);
                var gloss = SeededProject.FirstGloss + " proposed";
                var proposalId = CreateMeasuredProposal(projectPath, "single-measured",
                    CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, gloss);
                SnapshotDirectoryAtomic(_singleWorkDir, projectPath, _singleSnapshotDir);
                _single = (proposalId, gloss);
            }
            var restored = RestoreDirectory(_singleSnapshotDir, _singleWorkDir);
            return (restored, _single.Value.ProposalId, _single.Value.Gloss);
        }

        internal (string ProjectPath, string First, string Second) RestoreTwoAppliedButUnrecorded(PristineProjectFixture pristine)
        {
            if (_two is null)
            {
                var projectPath = SeedWorkDirectory(pristine, _twoWorkDir);
                var (first, second) = BuildTwoAppliedButUnrecorded(pristine, projectPath);
                SnapshotDirectoryAtomic(_twoWorkDir, projectPath, _twoSnapshotDir);
                _two = (first, second);
            }
            var restored = RestoreDirectory(_twoSnapshotDir, _twoWorkDir);
            return (restored, _two.Value.First, _two.Value.Second);
        }

        private static string SeedWorkDirectory(PristineProjectFixture pristine, string workDir)
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
            var copiedPath = pristine.CopyProjectFile();
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            CopyDirectory(copiedDir, workDir);
            return Path.Combine(workDir, Path.GetFileName(copiedPath));
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            CopyDirectory(sourceDir, stagingDir);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
            Directory.Move(stagingDir, targetDir);
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                Directory.Delete(workDir, recursive: true);
            }
            CopyDirectory(snapshotDir, workDir);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            return workFwDataPath;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch { /* best effort cleanup of test scratch */ }
        }
    }

    [Theory]
    [InlineData("declined", "Declined")]
    [InlineData("withdrawn", "Withdrawn")]
    [InlineData("superseded", "Superseded")]
    public void ApplyRefusesAClosedProposalWithoutChangingTheProject(string status, string statusWord)
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        string? replacementId = null;
        switch (status)
        {
            case "declined":
                Assert.True(ProposalCommands.Reject(new RejectRequest(projectPath, "1.0", proposalId), TestActors.Person).Succeeded);
                break;
            case "withdrawn":
                Assert.True(ProposalCommands.Withdraw(new RejectRequest(projectPath, "1.0", proposalId), TestActors.Person).Succeeded);
                break;
            case "superseded":
                replacementId = CreateMeasuredProposal(projectPath, "replacement",
                    CanonicalId.FromGuid(seed.FirstSenseId).Value, SeededProject.FirstGloss + " replacement");
                Assert.True(ProposalCommands.Supersede(new SupersedeRequest(
                    projectPath, "1.0", proposalId, replacementId), TestActors.Person).Succeeded);
                break;
        }

        var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person));

        Assert.False(outcome.Succeeded);
        Assert.Equal("proposal.invalid-status", outcome.Refusal?.Code);
        Assert.Equal(FailureReason.Refused, outcome.Refusal?.Reason);
        Assert.Contains(statusWord, outcome.Refusal!.Message, StringComparison.Ordinal);
        if (replacementId is null)
            Assert.Contains("Reopen", outcome.Refusal.Message, StringComparison.Ordinal);
        else
        {
            Assert.Contains(replacementId, outcome.Refusal.Message, StringComparison.Ordinal);
            Assert.Contains("Open", outcome.Refusal.Message, StringComparison.Ordinal);
        }
        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, SeededProject.FirstGloss);
    }

    [Fact]
    public void ADeferredProposalCanStillBeApplied()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, gloss) = shared.RestoreSingleMeasured(pristine);
        Assert.True(ProposalCommands.Defer(new DeferRequest(projectPath, "1.0", proposalId), TestActors.Person).Succeeded);

        var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(proposalId, outcome.Value!.ProposalId);
        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);
    }

    [Fact]
    public void PendingDraftCannotBeStagedBetweenAuthorizationAndMutation()
    {
        var (path, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", PendingChanges.DraftName, "Pending"), TestActors.Person).Succeeded);
        CommandOutcome<SetGlossAddedResponse>? staged = null;
        var reachedSave = false;
        try
        {
            ProposalCommands.BeforeDraftSave.Value = _ => reachedSave = true;
            ProposalCommands.ApplyLoaderOverride.Value = () =>
            {
                staged = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", PendingChanges.DraftName,
                    CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "pending"), TestActors.Person);
                return new FwDataProjectLoader();
            };
            var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposalId, TestActors.Person, Force: true));
            Assert.True(reachedSave);
            Assert.NotNull(staged);
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.Equal("draft.revision-conflict", staged!.Refusal?.Code);
        }
        finally
        {
            ProposalCommands.BeforeDraftSave.Value = null;
            ProposalCommands.ApplyLoaderOverride.Value = null;
        }
    }

    [Fact]
    public void ReopeningThePendingProposalCannotRaceAnApply()
    {
        var path = pristine.CopyProjectFile();
        using (var database = ProjectMotifDatabase.Open(path))
            PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", PendingChanges.DraftName,
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag,
            SeededProject.FirstGloss + " pending"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, PendingChanges.DraftName, "Clarify a gloss", "Record the intended meaning.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        var request = new ReopenRequest(path, "1.0", PendingChanges.DraftName, proposalId);
        using (var lease = ProjectApplyLease.TryAcquire(path))
        {
            Assert.NotNull(lease);
            var refused = ProposalCommands.Reopen(request, TestActors.Person);
            Assert.Equal(RefusalCodes.ApplyInProgress, refused.Refusal?.Code);
        }
        var reopened = ProposalCommands.Reopen(request, TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
    }

    [Fact]
    public void CoreApplyRechecksThePendingDraftBeforeMutation()
    {
        var (path, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        var target = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", PendingChanges.DraftName, "Pending"), TestActors.Person).Succeeded);
        string emptyJson;
        using (var database = ProjectMotifDatabase.Open(path))
            emptyJson = new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!;
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", PendingChanges.DraftName,
            target, NewLangProjFixture.AnalysisTag, "pending"), TestActors.Person).Succeeded);
        string stagedJson;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            stagedJson = repository.GetDraft(PendingChanges.DraftName).ProposalJson!;
            Assert.True(repository.TrySaveDraft(PendingChanges.DraftName, stagedJson, emptyJson));
        }
        try
        {
            ProposalCommands.ApplyLoaderOverride.Value = () =>
            {
                using var database = ProjectMotifDatabase.Open(path);
                Assert.True(new ProposalRepository(database).TrySaveDraft(PendingChanges.DraftName, emptyJson, stagedJson));
                return new FwDataProjectLoader();
            };
            var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposalId, TestActors.Person, Force: true));
            Assert.Equal(RefusalCodes.ApplyPendingChanges, applied.Refusal?.Code);
            AssertGlossOnDisk(path, pristine.Seed.FirstSenseId, NewLangProjFixture.AnalysisTag, SeededProject.FirstGloss);
        }
        finally { ProposalCommands.ApplyLoaderOverride.Value = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoreApplyRefusesAFinalizedProposalWhilePendingChangesExist(bool force)
    {
        var (path, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        var target = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", PendingChanges.DraftName, "Pending"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", PendingChanges.DraftName,
            target, NewLangProjFixture.AnalysisTag, "pending"), TestActors.Person).Succeeded);
        var outcome = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposalId, TestActors.Person, force));
        Assert.Equal(RefusalCodes.ApplyPendingChanges, outcome.Refusal?.Code);
        AssertGlossOnDisk(path, pristine.Seed.FirstSenseId, NewLangProjFixture.AnalysisTag, SeededProject.FirstGloss);
    }

    [Fact]
    public void CoreApplyAllowsAFinalizedProposalWhenThePendingDraftIsEmpty()
    {
        var (path, proposalId, gloss) = shared.RestoreSingleMeasured(pristine);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", PendingChanges.DraftName, "Pending"), TestActors.Person).Succeeded);
        var outcome = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposalId, TestActors.Person, Force: true));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        AssertGlossOnDisk(path, pristine.Seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);
    }

    // A connection used after its handle closed is a Motif defect: it surfaces, never as apply.drift.
    [Fact]
    public void ADisposedObjectInTheApplyBodyIsNotLabelledDrift()
    {
        var (projectPath, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        ProposalCommands.DisposedInApplyForTest.Value = projectPath;
        try
        {
            Assert.Throws<ObjectDisposedException>(() => ProposalCommands.Apply(new ApplyRequest(
                projectPath, "1.0", proposalId, TestActors.Person, Force: true)));
        }
        finally { ProposalCommands.DisposedInApplyForTest.Value = null; }
    }

    // A parallel test setting its own fault between this set and the Apply must not change this one.
    [Fact]
    public async Task ADisposedFaultSetForAnotherProjectBetweenTheSetAndTheApplyDoesNotDisturbThisOne()
    {
        var (projectPath, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        ProposalCommands.DisposedInApplyForTest.Value = projectPath;
        try
        {
            await Task.Run(() => ProposalCommands.DisposedInApplyForTest.Value = MachineScope.Scratch("another-project.fwdata"));

            Assert.Throws<ObjectDisposedException>(() => ProposalCommands.Apply(new ApplyRequest(
                projectPath, "1.0", proposalId, TestActors.Person, Force: true)));
        }
        finally { ProposalCommands.DisposedInApplyForTest.Value = null; }
    }

    [Fact]
    public void ReceiptWriteFailureAfterSavedApplyIsStoreInconsistent()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, gloss) = shared.RestoreSingleMeasured(pristine);
        using (TestPoints.FailReceiptWriteFor.Set(projectPath))
        {
            var outcome = ProposalCommands.Apply(new ApplyRequest(
                projectPath, "1.0", proposalId, TestActors.Person, Force: true));

            Assert.False(outcome.Succeeded);
            Assert.Equal("apply.reconciliation-needed", outcome.Refusal!.Code);
            Assert.Equal(FailureReason.StoreInconsistent, outcome.Refusal.Reason);
            Assert.Equal(4, FailureEnvelope.ExitCodeFor(outcome.Refusal.Reason));
        }

        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);

        using var failedStore = ProjectMotifDatabase.Open(projectPath);
        using var connection = failedStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    // A save that returns without reaching the file is not logged as applied.
    [Fact]
    public void ASaveThatDoesNotLandIsRefusedAndNothingIsRecordedAsApplied()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        try
        {
            using var _hook1 = ApplySaveCheck.Pause.Set(TimeSpan.FromMilliseconds(10));
            ProposalCommands.ApplyLoaderOverride.Value = static () => new SaveThatDoesNotLand();
            var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

            Assert.False(outcome.Succeeded);
            Assert.Equal("apply.not-saved", outcome.Refusal!.Code);
            Assert.Contains("Nothing was recorded as applied", outcome.Refusal.Message, StringComparison.Ordinal);
            Assert.Contains("applying again is safe", outcome.Refusal.Message, StringComparison.Ordinal);
        }
        finally
        {
            ProposalCommands.ApplyLoaderOverride.Value = null;
        }

        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, SeededProject.FirstGloss);
        using var store = ProjectMotifDatabase.Open(projectPath);
        using var connection = store.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    // The save lands during the third pause; a fake sleeper keeps the test independent of the clock.
    [Fact]
    public void ASaveThatLandsLateIsFoundByTheBoundedReRead()
    {
        var path = MachineScope.UniqueScratch("apply-late-", ".fwdata");
        var id = Guid.NewGuid();
        var pauses = 0;
        try
        {
            File.WriteAllText(path, "<x/>");
            using var _hook2 = ApplySaveCheck.Sleep.Set(_ =>
            {
                if (++pauses == 3)
                    File.WriteAllText(path, "<x><Version val=\"" + id.ToString("D") + "\"/></x>");
            });
            ApplySaveCheck.RequireOnDisk(path, id);
            Assert.True(pauses >= 1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class SaveThatDoesNotLand : FwDataProjectLoader
    {
        public override void Save(LcmCache cache) { }
    }

    // After the project is saved, a busy store is an unknown outcome to reconcile, never a Busy to retry.
    [Fact]
    public void ABusyStoreAfterApplySavedTheProjectNeedsReconciliationNotARetry()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, gloss) = shared.RestoreSingleMeasured(pristine);
        using (TestPoints.BusyReceiptWriteFor.Set(projectPath))
        {
            var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

            Assert.False(outcome.Succeeded);
            Assert.Equal("apply.reconciliation-needed", outcome.Refusal!.Code);
            Assert.Equal(FailureReason.StoreInconsistent, outcome.Refusal.Reason);
            Assert.Equal("5", outcome.Refusal.Facts["causeSqliteCode"]);
            Assert.Contains("SqliteException", outcome.Refusal.Facts["cause"], StringComparison.Ordinal);
            Assert.Contains("motif apply --proposal " + proposalId, outcome.Refusal.Message, StringComparison.Ordinal);
        }
        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);
        Assert.True(ProjectReconciliationMarker.Exists(projectPath));
        var (entries, unknown) = ProjectReconciliationMarker.Read(projectPath);
        Assert.False(unknown);
        Assert.Equal((ReconciliationBoundary.ReceiptRecording, proposalId), Assert.Single(entries));
        Assert.True(ProjectReconciliationMarker.ClearableByCommand(projectPath, out _));
        Assert.Equal("proposed", StoredStatus(projectPath, proposalId));
        const string tried = "2026-01-02T03:04:05.0000000Z";
        RecordTrialJob(projectPath, proposalId, tried);

        var recovered = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

        Assert.True(recovered.Succeeded, recovered.Refusal?.Message);
        Assert.True(recovered.Value!.AlreadyApplied);
        Assert.Contains("recorded", recovered.Value.ResultNote, StringComparison.Ordinal);
        // A Receipt recorded from the applied log still says the Proposal was tried.
        Assert.Equal(tried, ReceiptValue(projectPath, proposalId, "$.firstTrialUtc"));
        // Whether the Apply that saved the project was forced is not known, and the Receipt says so.
        Assert.Contains("notRecorded", ReceiptValue(projectPath, proposalId, "$.forced") ?? "", StringComparison.Ordinal);
        Assert.False(ProjectReconciliationMarker.Exists(projectPath));
        Assert.Equal("applied", StoredStatus(projectPath, proposalId));
        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);
    }

    // A marker that could not be written leaves only the store saying `proposed`; applying again still repairs it.
    [Fact]
    public void ApplyingAgainRecordsAnApplyTheStoreNeverHeardOfEvenWithoutAMarker()
    {
        var (projectPath, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        Assert.True(ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true)).Succeeded);
        using (var database = ProjectMotifDatabase.Open(projectPath))
        using (var connection = database.OpenConnection())
        {
            foreach (var sql in new[] { "DELETE FROM Receipts;", "UPDATE Proposals SET Status = 'proposed';" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }
        Assert.False(ProjectReconciliationMarker.Exists(projectPath));

        var recovered = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

        Assert.True(recovered.Succeeded, recovered.Refusal?.Message);
        Assert.True(recovered.Value!.AlreadyApplied);
        Assert.Equal("applied", StoredStatus(projectPath, proposalId));
    }

    // While the warning stands, an Apply the log does not hold is refused and the warning kept.
    [Fact]
    public void AProposalTheLogDoesNotHoldIsRefusedWhileTheWarningStands()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, _) = shared.RestoreSingleMeasured(pristine);
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.Save, proposalId);

        var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

        Assert.False(outcome.Succeeded);
        Assert.Equal("apply.reconciliation-needed", outcome.Refusal!.Code);
        Assert.Contains("Refresh", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.True(ProjectReconciliationMarker.Exists(projectPath));
        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, SeededProject.FirstGloss);
    }

    [Fact]
    public void RecoveringOneProposalAlsoRecordsTheOtherSavedApplyAndThenClearsTheWarning()
    {
        var (projectPath, first, second) = shared.RestoreTwoAppliedButUnrecorded(pristine);
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.ReceiptRecording, first);
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.ReceiptRecording, second);

        Assert.True(ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", first, TestActors.Person, Force: true)).Succeeded);

        Assert.Equal("applied", StoredStatus(projectPath, second));
        Assert.False(ProjectReconciliationMarker.Exists(projectPath));
    }

    [Fact]
    public void RecoveringOneProposalKeepsTheWarningWhileAnotherSavedApplyCannotBeRecorded()
    {
        var (projectPath, first, second) = shared.RestoreTwoAppliedButUnrecorded(pristine);
        var digest = LoggedDigest(projectPath, second);
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace(digest, new string('0', digest.Length)));
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.ReceiptRecording, first);
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.ReceiptRecording, second);

        Assert.True(ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", first, TestActors.Person, Force: true)).Succeeded);

        Assert.Equal("proposed", StoredStatus(projectPath, second));
        Assert.True(ProjectReconciliationMarker.Exists(projectPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACommandNeverClearsAWarningThatNeedsAPersonToLook(bool oldTextOnlyMarker)
    {
        var (projectPath, first, _) = shared.RestoreTwoAppliedButUnrecorded(pristine);
        if (oldTextOnlyMarker) ProjectReconciliationMarker.Mark(projectPath);
        else ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.Save, first);

        var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", first, TestActors.Person, Force: true));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("applied", StoredStatus(projectPath, first));
        Assert.True(ProjectReconciliationMarker.Exists(projectPath));
    }

    [Fact]
    public void RecordUnrecordedAppliesRecordsMatchesAndKeepsTheWarningForAMismatch()
    {
        var (projectPath, first, second) = shared.RestoreTwoAppliedButUnrecorded(pristine);
        var digest = LoggedDigest(projectPath, second);
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace(digest, new string('0', digest.Length)));
        ProjectReconciliationMarker.Mark(projectPath);

        var outcome = ProposalCommands.RecordUnrecordedApplies(projectPath, "1.0");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, outcome.Value!.Recorded);
        Assert.Equal(1, outcome.Value.Unresolved);
        Assert.Equal("applied", StoredStatus(projectPath, first));
        Assert.Equal("proposed", StoredStatus(projectPath, second));
        Assert.True(ProjectReconciliationMarker.Exists(projectPath));
        var refused = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", second, TestActors.Person, Force: true));
        Assert.Equal("apply.applied-content-mismatch", refused.Refusal?.Code);
        Assert.Contains("Refresh", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordUnrecordedAppliesClearsTheWarningOnceNothingIsOutstanding()
    {
        var (projectPath, first, second) = shared.RestoreTwoAppliedButUnrecorded(pristine);
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.Save, first);

        var outcome = ProposalCommands.RecordUnrecordedApplies(projectPath, "1.0");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, outcome.Value!.Recorded);
        Assert.Equal(0, outcome.Value.Unresolved);
        Assert.Equal("applied", StoredStatus(projectPath, first));
        Assert.Equal("applied", StoredStatus(projectPath, second));
        Assert.False(ProjectReconciliationMarker.Exists(projectPath));
    }

    [Fact]
    public void AFailureRecordingAnotherProposalLeavesTheFirstAppliedAndTheWarningNamingTheOther()
    {
        var (projectPath, first, second) = shared.RestoreTwoAppliedButUnrecorded(pristine);
        ProjectReconciliationMarker.Mark(projectPath, ReconciliationBoundary.ReceiptRecording, first);
        using (var database = ProjectMotifDatabase.Open(projectPath))
        using (var connection = database.OpenConnection())
        using (var trigger = connection.CreateCommand())
        {
            // A Receipt for different content makes recording this Proposal fail without touching the schema.
            trigger.CommandText = "INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) " +
                "VALUES ('receipt/injected', '" + second + "', 'sha256:" + new string('0', 64) + "', '{}', 'now');";
            trigger.ExecuteNonQuery();
        }

        var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", first, TestActors.Person, Force: true));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains("stays", outcome.Value!.ResultNote, StringComparison.Ordinal);
        Assert.Equal("applied", StoredStatus(projectPath, first));
        Assert.Equal("proposed", StoredStatus(projectPath, second));
        var (entries, _) = ProjectReconciliationMarker.Read(projectPath);
        Assert.Contains((ReconciliationBoundary.ReceiptRecording, second), entries);
    }

    [Fact]
    public void AnOldTextOnlyWarningStaysForTheWindowEvenAfterEntriesAreAppended()
    {
        var path = MachineScope.UniqueScratch("old-marker-", ".fwdata");
        try
        {
            ProjectReconciliationMarker.Mark(path);
            ProjectReconciliationMarker.Mark(path, ReconciliationBoundary.ReceiptRecording, "proposal/x");

            Assert.False(ProjectReconciliationMarker.ClearableByCommand(path, out _));
        }
        finally { ProjectReconciliationMarker.Clear(path); }
    }

    private static (string First, string Second) BuildTwoAppliedButUnrecorded(PristineProjectFixture pristine, string projectPath)
    {
        var first = CreateMeasuredProposal(projectPath, "unrecorded-one",
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, SeededProject.FirstGloss + " one");
        var second = CreateMeasuredProposal(projectPath, "unrecorded-two",
            CanonicalId.FromGuid(pristine.Seed.SecondSenseId).Value, SeededProject.FirstGloss + " two");
        string secondAnchor;
        using (var database = ProjectMotifDatabase.Open(projectPath))
            secondAnchor = new ProposalRepository(database).Get(CanonicalId.Parse(second)).AnchorJson!;
        Assert.True(ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", first, TestActors.Person, Force: true)).Succeeded);
        // Applying the first drifts every other anchor; the second's footprint is untouched, so its anchor still holds.
        using (var database = ProjectMotifDatabase.Open(projectPath))
            new ProposalRepository(database).SetAnchor(CanonicalId.Parse(second), secondAnchor);
        Assert.True(ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", second, TestActors.Person, Force: true)).Succeeded);
        var ids = new List<string> { first, second };
        using (var database = ProjectMotifDatabase.Open(projectPath))
        using (var connection = database.OpenConnection())
            foreach (var sql in new[] { "DELETE FROM Receipts;", "UPDATE Proposals SET Status = 'proposed';" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        return (ids[0], ids[1]);
    }

    private static string LoggedDigest(string projectPath, string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        var digest = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)).IntentDigest!;
        return digest["sha256:".Length..];
    }

    private static string StoredStatus(string projectPath, string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        return new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)).Status;
    }

    [Fact]
    public void FailureAfterReceiptRecordingStillReturnsAppliedSuccess()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, gloss) = shared.RestoreSingleMeasured(pristine);
        using (TestPoints.FailAfterReceiptFor.Set(projectPath))
        {
            var outcome = ProposalCommands.Apply(new ApplyRequest(
                projectPath, "1.0", proposalId, TestActors.Person, Force: true));

            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal(proposalId, outcome.Value!.ProposalId);
            Assert.Contains("The apply succeeded. Finish this stage with `motif baseline capture --project \"", outcome.Value.ResultNote,
                StringComparison.Ordinal);
            Assert.Contains("post-receipt housekeeping could not be completed", outcome.Value.ResultNote,
                StringComparison.Ordinal);
            var log = ProjectDiagnosticLog.PathFor(projectPath);
            Assert.Contains(log, outcome.Value.ResultNote, StringComparison.Ordinal);
            Assert.Contains("Injected post-receipt failure.", File.ReadAllText(log), StringComparison.Ordinal);
        }

        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);
        using var store = ProjectMotifDatabase.Open(projectPath);
        using var connection = store.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void ACacheThatFailsToCloseAfterApplyStillReturnsAppliedSuccessWithANote()
    {
        var seed = pristine.Seed;
        var (projectPath, proposalId, gloss) = shared.RestoreSingleMeasured(pristine);
        using (TestPoints.FailCacheDisposeFor.Set(projectPath))
        {
            var outcome = ProposalCommands.Apply(new ApplyRequest(projectPath, "1.0", proposalId, TestActors.Person, Force: true));

            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Contains("could not close the project cleanly", outcome.Value!.ResultNote, StringComparison.Ordinal);
            Assert.Contains("Injected cache disposal failure.",
                File.ReadAllText(ProjectDiagnosticLog.PathFor(projectPath)), StringComparison.Ordinal);
        }

        AssertGlossOnDisk(projectPath, seed.FirstSenseId, NewLangProjFixture.AnalysisTag, gloss);
    }

    [Fact]
    public void ApplysUnitOfWorkCannotBeCancelledByCtrlC()
    {
        // The CLI's Ctrl+C token reaches the Dry Run wait only; a cancelled Apply would be half a unit of work.
        var applies = typeof(ProposalCommands).GetMethods().Where(method => method.Name == "Apply").ToArray();

        Assert.NotEmpty(applies);
        Assert.All(applies, method => Assert.DoesNotContain(method.GetParameters(),
            parameter => parameter.ParameterType == typeof(System.Threading.CancellationToken)));
    }

    internal static string CreateMeasuredProposal(string projectPath, string draftName, string target, string gloss)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(
            projectPath, "1.0", draftName, null), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(
            projectPath, "1.0", draftName, target, NewLangProjFixture.AnalysisTag,
            gloss), TestActors.Person).Succeeded);
        DraftRationale.Author(projectPath, draftName, "Clarify a gloss",
            "Record the intended lexical meaning before applying the Proposal.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, "1.0", draftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dry = DryRunJobRunner.Run(projectPath, "1.0", finalized.Value!.ProposalId);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        return finalized.Value.ProposalId;
    }

    private static void RecordTrialJob(string projectPath, string proposalId, string createdUtc)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        new JobRepository(database).Create("job/tried", ProjectWorkspaceKey.Compute(database.Project), "trial", "{}", createdUtc);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc=$at, TrialProposalId=$p WHERE JobId='job/tried';";
        command.Parameters.AddWithValue("$at", createdUtc);
        command.Parameters.AddWithValue("$p", proposalId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static string? ReceiptValue(string projectPath, string proposalId, string path)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(ReceiptJson, $path) FROM Receipts WHERE ProposalId = $p;";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$p", proposalId);
        return command.ExecuteScalar() as string;
    }

    private static void AssertGlossOnDisk(string projectPath, Guid senseGuid, string writingSystem, string expected)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(projectPath);
        var wsHandle = cache.WritingSystemFactory.GetWsFromStr(writingSystem);
        var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseGuid);
        Assert.Equal(expected, sense.Gloss.get_String(wsHandle).Text);
    }

}
