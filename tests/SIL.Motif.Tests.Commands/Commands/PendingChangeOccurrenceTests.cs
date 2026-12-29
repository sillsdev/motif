using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class PendingChangeOccurrenceTests(
    PristineProjectFixture pristine,
    PendingChangeOccurrenceTests.SharedOccurrenceFixture shared)
    : IClassFixture<PendingChangeOccurrenceTests.SharedOccurrenceFixture>
{
    private const string ProductVersion = "1.0";

    /// <summary>Reuses checkpointed base and repeated-word snapshots at stable work paths across tests.</summary>
    public sealed class SharedOccurrenceFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-pending-occurrence-");
        private readonly List<string> _workDirs = [];
        private ProjectSnapshot? _baseUncaptured;
        private ProjectSnapshot? _baseCaptured;
        private CollectedSnapshot? _baseCollected;
        private CollectedSnapshot? _repeatedCollected;

        internal Scenario RestoreBaseUncaptured(PristineProjectFixture pristine)
        {
            var template = EnsureBaseUncaptured(pristine);
            return Restore(template.SnapshotDir, template.WorkDir, template.Scenario);
        }

        internal Scenario RestoreBaseCaptured(PristineProjectFixture pristine)
        {
            var template = EnsureBaseCaptured(pristine);
            return Restore(template.SnapshotDir, template.WorkDir, template.Scenario);
        }

        internal (Scenario Scenario, PendingChangesSnapshot Pending) RestoreBaseCollected(
            PristineProjectFixture pristine)
        {
            if (_baseCollected is null)
            {
                var captured = EnsureBaseCaptured(pristine);
                var scenario = Restore(captured.SnapshotDir, captured.WorkDir, captured.Scenario);
                var pending = Collect(scenario);
                var snapshotDir = Path.Combine(_root, "base-collected-snapshot");
                SnapshotDirectoryAtomic(captured.WorkDir, scenario.Path, snapshotDir);
                _baseCollected = new CollectedSnapshot(captured.WorkDir, snapshotDir, scenario, pending);
            }
            return (Restore(_baseCollected.SnapshotDir, _baseCollected.WorkDir, _baseCollected.Scenario),
                _baseCollected.Pending);
        }

        internal (Scenario Scenario, PendingChangesSnapshot Pending) RestoreRepeatedCollected(
            PristineProjectFixture pristine)
        {
            if (_repeatedCollected is null)
            {
                var workDir = RegisterWorkDir("repeated-work");
                var projectDir = Path.Combine(workDir, "project");
                var workerRoot = Path.Combine(workDir, "worker");
                var snapshotDir = Path.Combine(_root, "repeated-collected-snapshot");
                DeleteWorkDirFailFast(workDir);

                string copiedDir;
                string fwDataName;
                SeededText text;
                Guid otherWordformId = Guid.Empty;
                Guid otherAnalysisId = Guid.Empty;
                using (var cache = pristine.NewScratch())
                {
                    text = SeededProject.SeedText(cache, pristine.Seed);
                    var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                        .GetObject(text.FirstParagraphId);
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    {
                        var otherWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                            .Create(TsStringUtils.MakeString("second-word", cache.DefaultVernWs));
                        otherWordformId = otherWordform.Guid;
                        var sourceAnalysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>()
                            .GetObject(text.ApprovedAnalysisId);
                        var otherAnalysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                        otherWordform.AnalysesOC.Add(otherAnalysis);
                        otherAnalysis.CategoryRA = sourceAnalysis.CategoryRA;
                        foreach (var sourceBundle in sourceAnalysis.MorphBundlesOS)
                        {
                            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                            otherAnalysis.MorphBundlesOS.Add(bundle);
                            bundle.MorphRA = sourceBundle.MorphRA;
                            bundle.MsaRA = sourceBundle.MsaRA;
                            if (sourceBundle.SenseRA is { } sense) bundle.SenseRA = sense;
                        }
                        otherAnalysisId = otherAnalysis.Guid;
                        while (paragraph.SegmentsOS[0].AnalysesRS.Count > 0)
                            paragraph.SegmentsOS[0].AnalysesRS.RemoveAt(0);
                        paragraph.SegmentsOS[0].AnalysesRS.Add(otherAnalysis);
                        paragraph.SegmentsOS[0].AnalysesRS.Add(otherAnalysis);
                        paragraph.Contents = TsStringUtils.MakeString("second-word second-word",
                            cache.DefaultVernWs);
                        paragraph.ParseIsCurrent = true;
                    });
                    copiedDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                    fwDataName = Path.GetFileName(cache.ProjectId.Path);
                    new FwDataProjectLoader().SavePrivate(cache);
                }

                CopyDirectory(copiedDir, projectDir);
                Directory.CreateDirectory(workerRoot);
                var scenario = new Scenario(Path.Combine(projectDir, fwDataName), workerRoot, text,
                    otherWordformId, otherAnalysisId);
                Capture(scenario);
                var pending = Collect(scenario, occurrenceIndex: 1);
                SnapshotDirectoryAtomic(workDir, scenario.Path, snapshotDir);
                _repeatedCollected = new CollectedSnapshot(workDir, snapshotDir, scenario, pending);
            }
            return (Restore(_repeatedCollected.SnapshotDir, _repeatedCollected.WorkDir,
                _repeatedCollected.Scenario), _repeatedCollected.Pending);
        }

        private ProjectSnapshot EnsureBaseUncaptured(PristineProjectFixture pristine)
        {
            if (_baseUncaptured is not null) return _baseUncaptured;
            var workDir = RegisterWorkDir("base-work");
            var snapshotDir = Path.Combine(_root, "base-uncaptured-snapshot");

            string copiedDir;
            string fwDataName;
            SeededText text;
            Guid otherWordformId = Guid.Empty;
            using (var cache = pristine.NewScratch())
            {
                text = SeededProject.SeedText(cache, pristine.Seed);
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                    .GetObject(text.FirstParagraphId);
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var otherWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString("second-word", cache.DefaultVernWs));
                    otherWordformId = otherWordform.Guid;
                    paragraph.SegmentsOS[0].AnalysesRS.Insert(1, otherWordform);
                    paragraph.Contents = TsStringUtils.MakeString(
                        $"{SeededProject.AnalysedWordForm} second-word{SeededProject.PunctuationForm}",
                        cache.DefaultVernWs);
                    paragraph.ParseIsCurrent = true;
                });
                copiedDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                fwDataName = Path.GetFileName(cache.ProjectId.Path);
                new FwDataProjectLoader().SavePrivate(cache);
            }

            // Cache is already disposed above so no .fwdata.lock is held when snapshotting.
            var stagingDir = snapshotDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(copiedDir, Path.Combine(stagingDir, "project"));
                Directory.CreateDirectory(Path.Combine(stagingDir, "worker"));
                if (Directory.Exists(snapshotDir))
                    Directory.Delete(snapshotDir, recursive: true);
                Directory.Move(stagingDir, snapshotDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
            var scenario = new Scenario(Path.Combine(workDir, "project", fwDataName),
                Path.Combine(workDir, "worker"), text, otherWordformId);
            _baseUncaptured = new ProjectSnapshot(workDir, snapshotDir, scenario);
            return _baseUncaptured;
        }

        private ProjectSnapshot EnsureBaseCaptured(PristineProjectFixture pristine)
        {
            if (_baseCaptured is not null) return _baseCaptured;
            var uncaptured = EnsureBaseUncaptured(pristine);
            var scenario = Restore(uncaptured.SnapshotDir, uncaptured.WorkDir, uncaptured.Scenario);
            Capture(scenario);
            var snapshotDir = Path.Combine(_root, "base-captured-snapshot");
            SnapshotDirectoryAtomic(uncaptured.WorkDir, scenario.Path, snapshotDir);
            _baseCaptured = new ProjectSnapshot(uncaptured.WorkDir, snapshotDir, scenario);
            return _baseCaptured;
        }

        private string RegisterWorkDir(string name)
        {
            var path = Path.Combine(_root, name);
            if (!_workDirs.Contains(path)) _workDirs.Add(path);
            return path;
        }

        private static Scenario Restore(string snapshotDir, string workDir, Scenario template)
        {
            var workStorePath = StorePathFor(template.Path);
            DeleteWorkDirFailFast(workDir);
            // Delete orphan WAL/SHM/journal only after the old workDir and main DB are gone.
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
            return template;
        }

        private static void DeleteWorkDirFailFast(string workDir)
        {
            if (!Directory.Exists(workDir)) return;
            QuiesceAllDatabases(workDir);
            Directory.Delete(workDir, recursive: true);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            QuiesceAllDatabases(sourceDir);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            CopyDirectoryAtomic(sourceDir, targetDir);
        }

        private static void CopyDirectoryAtomic(string sourceDir, string targetDir)
        {
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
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

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void QuiesceAllDatabases(string directory)
        {
            try
            {
                foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
                foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryQuiesce(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            foreach (var workDir in _workDirs)
            {
                if (!Directory.Exists(workDir)) continue;
                QuiesceAllDatabases(workDir);
                TryDeleteDirectory(workDir);
            }
            if (Directory.Exists(_root))
            {
                QuiesceAllDatabases(_root);
                TryDeleteDirectory(_root);
            }
        }

        private sealed record ProjectSnapshot(string WorkDir, string SnapshotDir, Scenario Scenario);
        private sealed record CollectedSnapshot(
            string WorkDir, string SnapshotDir, Scenario Scenario, PendingChangesSnapshot Pending);
    }

    [Fact]
    public void EnqueueDryRunAcceptsADraftAndFreezesItsContent()
    {
        var (project, pending) = shared.RestoreBaseCollected(pristine);
        using var database = ProjectMotifDatabase.Open(project.Path);
        var draft = new ProposalRepository(database).GetDraft(PendingChanges.DraftName);
        var draftContent = JsonSerializer.Deserialize<DraftDocument>(draft.ProposalJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var expected = ProposalCommands.BuildProposalJson(draftContent);

        var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(
            project.Path, ProductVersion, pending.DraftId!));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var job = new JobRepository(database).Get(queued.Value!.JobId)!;
        Assert.Equal(expected,
            DryRunJobInput.Parse(job.InputJson).Load(new ProposalRepository(database)).Proposal.ProposalJson);
    }

    [Fact]
    public void AChangedWordInTheSameSegmentIsUncertainAndApplyRefusesIt()
    {
        var (project, pending) = shared.RestoreBaseCollected(pristine);

        EditSentenceWord(project.Path, project.Text.FirstParagraphId, project.Text.FirstSegmentId,
            1, "changedword", "motifanalysed changedword.");
        var refusedApply = PendingChangesWorkflow.Apply(new ApplyPendingRequest(
            project.Path, pending.DraftId, pending.Revision, TestActors.Person));

        Assert.Equal("apply.change-uncertain", refusedApply.Refusal?.Code);
        Assert.Contains(Assert.Single(pending.Changes).ChangeId, refusedApply.Refusal!.Message,
            StringComparison.Ordinal);
        Assert.Contains("remove-pending-change", refusedApply.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AQueuedDryRunKeepsItsFrozenContentAndTheChangeCanBeApplied()
    {
        var (project, pending) = shared.RestoreBaseCollected(pristine);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(
            project.Path, ProductVersion, PendingChanges.DraftName, pending.Revision));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var runner = IsolatedRunner.Process(project.Root);
        var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(
            project.Path, ProductVersion, finalized.Value!.ProposalId));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);

        string frozenProposalJson;
        string operationId;
        using (var database = ProjectMotifDatabase.Open(project.Path))
        {
            var job = new JobRepository(database).Get(queued.Value!.JobId)!;
            var frozen = DryRunJobInput.Parse(job.InputJson).Load(new ProposalRepository(database));
            frozenProposalJson = frozen.Proposal.ProposalJson;
            using var proposal = JsonDocument.Parse(frozenProposalJson);
            operationId = proposal.RootElement.GetProperty("operations")[0].GetProperty("operationId")
                .GetString()!;
        }

        var reopened = ProposalCommands.Reopen(new ReopenRequest(project.Path, ProductVersion,
            "edited-after-enqueue", finalized.Value.ProposalId), TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
        var removed = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(project.Path,
            ProductVersion, "edited-after-enqueue", [operationId], Force: true));
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Equal(0, removed.Value!.OperationCount);
        using (var database = ProjectMotifDatabase.Open(project.Path))
        {
            var queuedAfterEdit = new JobRepository(database).Get(queued.Value.JobId)!;
            Assert.Equal(frozenProposalJson, DryRunJobInput.Parse(queuedAfterEdit.InputJson)
                .Load(new ProposalRepository(database)).Proposal.ProposalJson);
        }
        var discarded = ProposalCommands.DiscardDraft(new DiscardDraftRequest(project.Path, ProductVersion,
            "edited-after-enqueue"), TestActors.Person);
        Assert.True(discarded.Succeeded, discarded.Refusal?.Message);

        runner.Start(project.Path);
        try
        {
            var dryRun = JobCommands.WaitForDryRun(new WaitForDryRunRequest(
                project.Path, ProductVersion, finalized.Value.ProposalId, queued.Value!.JobId,
                TimeSpan.FromMinutes(2)));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);

            DryRunJobCompletion dryRunCompletion;
            using (var database = ProjectMotifDatabase.Open(project.Path))
                dryRunCompletion = DryRunJobCompletion.Parse(
                    new JobRepository(database).Get(queued.Value.JobId)!.ResultJson!);
            var missingBaselinePath = dryRunCompletion.SourceBaseline.FwDataPath;
            var movedBaselinePath = missingBaselinePath + ".temporarily-missing";
            File.Move(missingBaselinePath, movedBaselinePath);
            CommandOutcome<JobEnqueuedResponse> candidate;
            try
            {
                candidate = ParsimonyCommands.EnqueueCandidate(new EnqueueParsimonyCandidateRequest(
                    project.Path, ProductVersion, queued.Value.JobId, "P-adhoc-duplicate",
                    ParsimonyEvidenceScopeKind.ProjectApproved));
            }
            finally
            {
                File.Move(movedBaselinePath, missingBaselinePath);
            }
            Assert.False(candidate.Succeeded);
            Assert.Equal("parsimony.dry-run-evidence-missing", candidate.Refusal?.Code);
            Assert.Contains("Rerun its Dry Run", candidate.Refusal!.Message, StringComparison.Ordinal);

            var applied = ProposalCommands.Apply(new ApplyRequest(
                project.Path, ProductVersion, finalized.Value.ProposalId, TestActors.Person, Force: true));
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
        }
        finally
        {
            // Ensure the worker exits before the next test deletes the shared workDir.
            IsolatedRunner.TryWaitUntilExited(project.Root);
        }
    }

    [Fact]
    public void CandidateEnqueueRefusesOlderDryRunEvidenceWithRerunInstruction()
    {
        var project = shared.RestoreBaseCaptured(pristine);
        using var database = ProjectMotifDatabase.Open(project.Path);
        var projectKey = ProjectWorkspaceKey.Compute(
            new ProjectLocator(project.Path, Path.GetFileNameWithoutExtension(project.Path)));
        var now = JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);
        var jobs = new JobRepository(database);
        var oldDryRun = jobs.Create(CanonicalId.Mint("job/").Value, projectKey, JobCommands.DryRunKind,
            "{}", now);
        var claims = new JobClaims(database);
        var claimed = claims.Claim(projectKey, "legacy-dry-run-test", now, TimeSpan.FromMinutes(5));
        // Capture queues the Source index job ahead of this Dry Run; finish it so the claim reaches the Dry Run.
        while (claimed is not null && claimed.JobId != oldDryRun.JobId)
        {
            Assert.True(claims.Finish(claimed.JobId, claimed.ClaimToken!, JobStatus.Completed, JobFailureCategory.None, "{}"));
            claimed = claims.Claim(projectKey, "legacy-dry-run-test", now, TimeSpan.FromMinutes(5));
        }
        Assert.NotNull(claimed);
        jobs.PublishDryRun(oldDryRun.JobId, "{}", claimed.Version);
        Assert.True(claims.Finish(oldDryRun.JobId, claimed.ClaimToken!, JobStatus.CompletedDryRunOnly,
            JobFailureCategory.None, "{}"));

        var refused = ParsimonyCommands.EnqueueCandidate(new EnqueueParsimonyCandidateRequest(
            project.Path, ProductVersion, oldDryRun.JobId, "P-adhoc-duplicate",
            ParsimonyEvidenceScopeKind.ProjectApproved));

        Assert.False(refused.Succeeded);
        Assert.Equal("parsimony.dry-run-evidence-missing", refused.Refusal?.Code);
        Assert.Contains("Rerun its Dry Run", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordChangedInAnotherParagraphLeavesTheAnchoredChangeFitting()
    {
        var (project, _) = shared.RestoreBaseCollected(pristine);

        EditSentenceWord(project.Path, project.Text.SecondParagraphId, project.Text.SecondSegmentId,
            0, "changed-other-paragraph", "changed-other-paragraph");
        var fit = LiveFit(project);

        Assert.Equal("fits", fit.Status);
    }

    [Fact]
    public void CollectionStoresTheOccurrenceEvidenceAndRejectsAnAnchorOnAnotherWordform()
    {
        var (project, pending) = shared.RestoreBaseCollected(pristine);
        var evidence = ReadFingerprint(project.Path).Occurrence!;
        Assert.Equal(project.Text.TextId, evidence.Anchor.TextId);
        Assert.Equal(project.Text.FirstParagraphId, evidence.Anchor.ParagraphId);
        Assert.Equal(project.Text.FirstSegmentId, evidence.Anchor.SegmentId);
        Assert.Equal(0, evidence.Anchor.Index);
        Assert.Equal(CanonicalId.FromGuid(project.Text.AnalysedWordformId).Value, evidence.WordformId);
        Assert.Equal(CanonicalId.FromGuid(project.Text.ApprovedAnalysisId).Value, evidence.AnalysisId);
        Assert.True(evidence.ParseIsCurrent);
        Assert.StartsWith("sha256:", evidence.WordDigest, StringComparison.Ordinal);
        Assert.Equal("second-word", Assert.Single(evidence.Tokens, token => token.Index == 1).Form);

        var mismatch = PendingChanges.Put(new PutPendingChangeRequest(project.Path, ProductVersion,
            pending.Revision, new ChangeIntent("wrong-occurrence", AnalysisChangeKinds.Reject,
                CanonicalId.FromGuid(project.Text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(project.Text.ApprovedAnalysisId).Value,
                Occurrence: new OccurrenceAnchor(project.Text.TextId, project.Text.FirstParagraphId,
                    project.Text.FirstSegmentId, 1))), TestActors.Person);

        Assert.Equal("change.occurrence-wordform-mismatch", mismatch.Refusal?.Code);
    }

    [Fact]
    public void DeletingTheAnchoredSegmentMakesTheChangeUncertain()
    {
        var (project, _) = shared.RestoreBaseCollected(pristine);
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path))
        {
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                .GetObject(project.Text.FirstParagraphId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => paragraph.SegmentsOS[0].Delete());
            new FwDataProjectLoader().SavePrivate(cache);
        }

        var fit = LiveFit(project);

        Assert.Equal("uncertain", fit.Status);
        Assert.Contains("Segment", fit.Uncertainty!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AStaleParagraphParseMakesTheChangeUncertain()
    {
        var (project, _) = shared.RestoreBaseCollected(pristine);
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path))
        {
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                .GetObject(project.Text.FirstParagraphId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => paragraph.ParseIsCurrent = false);
            new FwDataProjectLoader().SavePrivate(cache);
        }

        var fit = LiveFit(project);

        Assert.Equal("uncertain", fit.Status);
        Assert.Contains("parse", fit.Uncertainty!.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PutRefusesAnOccurrenceWhenItsParagraphParseIsStale()
    {
        var project = shared.RestoreBaseUncaptured(pristine);
        SetParseCurrent(project.Path, project.Text.FirstParagraphId, false);
        Capture(project);
        var initial = PendingChanges.Load(new PendingChangesRequest(project.Path, ProductVersion));
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var intent = new ChangeIntent("stale-parse-change", AnalysisChangeKinds.Reject,
            CanonicalId.FromGuid(project.Text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
            StoredAnalysisId: CanonicalId.FromGuid(project.Text.ApprovedAnalysisId).Value,
            Occurrence: new OccurrenceAnchor(project.Text.TextId, project.Text.FirstParagraphId,
                project.Text.FirstSegmentId, 0));

        var put = PendingChanges.Put(new PutPendingChangeRequest(
            project.Path, ProductVersion, initial.Value!.Revision, intent), TestActors.Person);

        Assert.Equal("change.occurrence-unavailable", put.Refusal?.Code);
    }

    [Fact]
    public void SplittingTheAnchoredSegmentMakesTheChangeUncertain()
    {
        var (project, _) = shared.RestoreBaseCollected(pristine);
        SplitFirstSegment(project.Path, project.Text.FirstParagraphId);

        var fit = LiveFit(project);

        Assert.Equal("uncertain", fit.Status);
        Assert.Contains("Segment", fit.Uncertainty!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedWordformsWithAnInsertedMatchRemainUncertain()
    {
        var (project, _) = shared.RestoreRepeatedCollected(pristine);
        InsertRepeatedWordBeforeAnchor(project.Path, project.Text.FirstParagraphId,
            project.Text.FirstSegmentId);

        var fit = LiveFit(project);

        Assert.Equal("uncertain", fit.Status);
    }

    [Fact]
    public void InsertingPunctuationBeforeRepeatedWordsKeepsTheWordOrdinal()
    {
        var (project, _) = shared.RestoreRepeatedCollected(pristine);
        Assert.Equal(1, ReadOccurrenceWordPosition(project.Path));
        InsertPunctuationBeforeWords(project.Path, project.Text.FirstParagraphId, project.Text.FirstSegmentId);

        var fit = LiveFit(project);

        Assert.Equal("fits", fit.Status);
    }

    [Fact]
    public void MissingChangeMappingReplacesOtherReasonsAsBeforeOccurrenceEvidence()
    {
        var project = shared.RestoreBaseCaptured(pristine);
        Collect(project, includeOccurrence: false);
        ChangeTargetAnalysis(project.Path, project.Text.ApprovedAnalysisId, pristine.Seed.SecondEntryId);
        Capture(project);
        RemoveComposerProvenance(project.Path);

        var loaded = PendingChanges.Load(new PendingChangesRequest(project.Path, ProductVersion));

        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        Assert.Equal(["Change mapping or fingerprint is missing."], Assert.Single(loaded.Value!.FitSummary).Reasons);
    }

    [Fact]
    public void AChangedTargetAnalysisTakesPrecedenceOverSentenceUncertainty()
    {
        var (project, _) = shared.RestoreBaseCollected(pristine);
        EditSentenceWord(project.Path, project.Text.FirstParagraphId, project.Text.FirstSegmentId,
            1, "changedword", "motifanalysed changedword.");
        ChangeTargetAnalysis(project.Path, project.Text.ApprovedAnalysisId, pristine.Seed.SecondEntryId);

        var fit = LiveFit(project);

        Assert.Equal("no-longer-fits", fit.Status);
        Assert.Contains("reading", fit.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnUncertainChangeCannotBeAppliedWithForce()
    {
        var (project, pending) = shared.RestoreBaseCollected(pristine);
        EditSentenceWord(project.Path, project.Text.FirstParagraphId, project.Text.FirstSegmentId,
            1, "changedword", "motifanalysed changedword.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(
            project.Path, ProductVersion, PendingChanges.DraftName, pending.Revision));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        using (var database = ProjectMotifDatabase.Open(project.Path))
        {
            var anchor = new BoundDryRunAnchor(
                "sha256:" + new string('a', 64), "sha256:" + new string('b', 64),
                "sha256:" + new string('c', 64), "1.0", "11.0.0", "1", "20260925T000000Z");
            new ProposalRepository(database).SetAnchor(CanonicalId.Parse(finalized.Value!.ProposalId),
                JsonSerializer.Serialize(anchor));
        }

        var applied = ProposalCommands.Apply(new ApplyRequest(
            project.Path, ProductVersion, finalized.Value!.ProposalId, TestActors.Person, Force: true));

        Assert.Equal("apply.change-uncertain", applied.Refusal?.Code);
        Assert.Contains(Assert.Single(pending.Changes).ChangeId,
            applied.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("remove-pending-change", applied.Refusal.Message, StringComparison.Ordinal);
    }

    // Apply's own check of the saved project, without a new Baseline: where a change can be uncertain.
    private static ChangeFitResult LiveFit(Scenario project)
    {
        var pending = PendingChanges.Load(new PendingChangesRequest(project.Path, ProductVersion)).Value!;
        var finalized = DraftRationale.Finalize(new FinalizeRequest(
            project.Path, ProductVersion, PendingChanges.DraftName, pending.Revision));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var check = ProposalCommands.Preflight(new PreflightRequest(
            project.Path, ProductVersion, finalized.Value!.ProposalId));
        Assert.True(check.Succeeded, check.Refusal?.Message);
        return Assert.Single(check.Value!.Changes);
    }

    private static PendingChangesSnapshot Collect(Scenario project, int occurrenceIndex = 0,
        bool includeOccurrence = true)
    {
        var initial = PendingChanges.Load(new PendingChangesRequest(project.Path, ProductVersion));
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var anchor = new OccurrenceAnchor(project.Text.TextId, project.Text.FirstParagraphId,
            project.Text.FirstSegmentId, occurrenceIndex);
        var intent = new ChangeIntent("occurrence-change", AnalysisChangeKinds.Reject,
            CanonicalId.FromGuid(occurrenceIndex == 0 ? project.Text.AnalysedWordformId : project.OtherWordformId)
                .Value,
            occurrenceIndex == 0 ? SeededProject.AnalysedWordForm : "second-word",
            StoredAnalysisId: occurrenceIndex == 0
                ? CanonicalId.FromGuid(project.Text.ApprovedAnalysisId).Value
                : CanonicalId.FromGuid(project.OtherAnalysisId).Value,
            OriginPage: "Texts", Occurrence: includeOccurrence ? anchor : null);
        var put = PendingChanges.Put(new PutPendingChangeRequest(
            project.Path, ProductVersion, initial.Value!.Revision, intent), TestActors.Person);
        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.Equal("fits", Assert.Single(put.Value!.FitSummary).Status);
        return put.Value;
    }

    private static void EditSentenceWord(string path, Guid paragraphId, Guid segmentId,
        int analysisIndex, string replacementForm, string contents)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().GetObject(paragraphId);
        var segment = cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(segmentId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var replacement = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(replacementForm, cache.DefaultVernWs));
            segment.AnalysesRS.RemoveAt(analysisIndex);
            segment.AnalysesRS.Insert(analysisIndex, replacement);
            paragraph.Contents = TsStringUtils.MakeString(contents, cache.DefaultVernWs);
            paragraph.ParseIsCurrent = true;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        Touch(path);
    }

    private static void SetParseCurrent(string path, Guid paragraphId, bool current)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().GetObject(paragraphId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => paragraph.ParseIsCurrent = current);
        new FwDataProjectLoader().SavePrivate(cache);
        Touch(path);
    }

    private static void SplitFirstSegment(string path, Guid paragraphId)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().GetObject(paragraphId);
        var original = paragraph.SegmentsOS[0];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var first = cache.ServiceLocator.GetInstance<ISegmentFactory>().Create();
            var second = cache.ServiceLocator.GetInstance<ISegmentFactory>().Create();
            paragraph.SegmentsOS.Add(first);
            paragraph.SegmentsOS.Add(second);
            first.AnalysesRS.Add(original.AnalysesRS[0]);
            second.AnalysesRS.Add(original.AnalysesRS[1]);
            second.AnalysesRS.Add(original.AnalysesRS[2]);
            original.Delete();
            paragraph.Contents = TsStringUtils.MakeString("analysed-word. second-word.", cache.DefaultVernWs);
            paragraph.ParseIsCurrent = true;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        Touch(path);
    }

    private static void InsertRepeatedWordBeforeAnchor(string path, Guid paragraphId, Guid segmentId)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().GetObject(paragraphId);
        var segment = cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(segmentId);
        var same = segment.AnalysesRS[0];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            segment.AnalysesRS.Insert(0, same);
            paragraph.Contents = TsStringUtils.MakeString("second-word second-word second-word",
                cache.DefaultVernWs);
            paragraph.ParseIsCurrent = true;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        Touch(path);
    }

    private static void InsertPunctuationBeforeWords(string path, Guid paragraphId, Guid segmentId)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().GetObject(paragraphId);
        var segment = cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(segmentId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var punctuation = cache.ServiceLocator.GetInstance<IPunctuationFormFactory>().Create();
            punctuation.Form = TsStringUtils.MakeString(",", cache.DefaultVernWs);
            segment.AnalysesRS.Insert(0, punctuation);
            paragraph.Contents = TsStringUtils.MakeString(", second-word second-word", cache.DefaultVernWs);
            paragraph.ParseIsCurrent = true;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        Touch(path);
    }

    private static void ChangeTargetAnalysis(string path, Guid analysisId, Guid entryId)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(analysisId);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            analysis.MorphBundlesOS[0].MorphRA = entry.LexemeFormOA);
        new FwDataProjectLoader().SavePrivate(cache);
        Touch(path);
    }

    private static void Touch(string path) => File.SetLastWriteTimeUtc(path,
        File.GetLastWriteTimeUtc(path).AddMinutes(1));

    private static void Capture(Scenario project)
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.Path), project.Root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    private static string PendingIntentDigest(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var draftRecord = new ProposalRepository(database).GetDraft(PendingChanges.DraftName);
        var draft = JsonSerializer.Deserialize<DraftDocument>(draftRecord.ProposalJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        return IntentDigest.Compute(proposal);
    }

    private static void RemoveComposerProvenance(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var current = repository.GetDraft(PendingChanges.DraftName);
        var draft = JsonSerializer.Deserialize<DraftDocument>(current.ProposalJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        draft.ComposerProvenance.Clear();
        var replacement = JsonSerializer.Serialize(draft, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(repository.TrySaveDraft(PendingChanges.DraftName, current.ProposalJson!, replacement));
    }

    private static int ReadOccurrenceWordPosition(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var draftRecord = new ProposalRepository(database).GetDraft(PendingChanges.DraftName);
        using var document = JsonDocument.Parse(draftRecord.ProposalJson!);
        return document.RootElement.GetProperty("operations")[0].GetProperty("extensions")
            .GetProperty("changeFit").GetProperty("occurrence").GetProperty("wordPosition").GetInt32();
    }

    private static ChangeFitFingerprint ReadFingerprint(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var draftRecord = new ProposalRepository(database).GetDraft(PendingChanges.DraftName);
        var draft = JsonSerializer.Deserialize<DraftDocument>(draftRecord.ProposalJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var fit = draft.Operations[0].Extensions!.Value.GetProperty("changeFit");
        return JsonSerializer.Deserialize<ChangeFitFingerprint>(fit.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    internal sealed record Scenario(string Path, string Root, SeededText Text, Guid OtherWordformId,
        Guid OtherAnalysisId = default);
}
