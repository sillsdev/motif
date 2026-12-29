using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker;
using CandidateEvidenceBuilder = SIL.Motif.Worker.Parsimony.ParsimonyCandidateEvidenceBuilder;
using Xunit;

namespace SIL.Motif.Tests.Worker;

[Collection(LcmCacheTestCollection.Name)]
public sealed class ParsimonyCandidateEvidenceTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch(nameof(ParsimonyCandidateEvidenceTests), Guid.NewGuid().ToString("N"));
    private readonly PristineProjectFixture _pristine;
    private readonly SeededProject _seed;
    private readonly ProjectLocator _project;
    private readonly MotifDatabase _database;
    private readonly JobRepository _jobs;
    private readonly BaselineRepository _baselines;
    private readonly BaselineToken _token;
    private readonly string _projectKey;
    private readonly string _publishedRoot;
    private readonly string _publishedFwDataPath;
    private Guid _prohibitionGuid;

    public ParsimonyCandidateEvidenceTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _seed = pristine.Seed;
        Directory.CreateDirectory(_root);
        var template = PublishedBaselineTemplate<AdhocIds>.Get("adhoc-prohibition-text", pristine, master =>
        {
            var prohibitionGuid = SeedAdhocProhibition(master);
            SeededProject.SeedText(master, _seed);
            return new AdhocIds(prohibitionGuid);
        });
        _prohibitionGuid = template.Metadata.ProhibitionGuid;
        _publishedRoot = Path.Combine(_root, "baselines", new string('c', 64));
        _publishedFwDataPath = template.CopyTo(_publishedRoot);
        _project = new ProjectLocator(Path.Combine(_root, "live", NewLangProjFixture.ProjectName + ".fwdata"),
            "candidate-evidence-project");
        Directory.CreateDirectory(Path.GetDirectoryName(_project.FullFwDataPath)!);
        File.WriteAllText(_project.FullFwDataPath, "the live project is not candidate storage");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "motif.db"), _project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _jobs = new JobRepository(_database);
        _baselines = new BaselineRepository(_database);
        _projectKey = ProjectWorkspaceKey.Compute(_project);
        _token = new BaselineToken("candidate-evidence-project", "sha256:" + new string('1', 64),
            "projection-v1", "2026-10-07T00:00:00Z", "sha256:" + new string('2', 64));
        _baselines.Record(_projectKey,
            new BaselinePublication(_publishedRoot, _publishedFwDataPath, _token),
            DateTimeOffset.Parse("2026-10-07T00:00:00Z"), DateTimeOffset.Parse("2026-10-07T00:00:00Z"),
            template.Projection, template.Summary);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void PrerequisiteRevisionRemainsPinnedAfterItsDraftChanges()
    {
        var prerequisiteId = CanonicalId.Mint("proposal/");
        var prerequisiteJson = Proposal(prerequisiteId, Guid.NewGuid(), "original prerequisite");
        var prerequisite = StoredProposalRevision.Save(_database, prerequisiteJson);
        var requested = Proposal(CanonicalId.Mint("proposal/"), Guid.NewGuid(), "requested change",
            [prerequisiteId.Value]);
        var frozenJob = new DryRunJobInput(DryRunJobInput.CurrentSchemaVersion,
            StoredProposalRevision.Save(_database, requested), [prerequisite], null);
        var serialized = JsonSerializer.Serialize(frozenJob);

        StoredProposalRevision.Save(_database, Proposal(prerequisiteId, Guid.NewGuid(), "later revision"));

        var content = DryRunJobInput.Parse(serialized).Load(_database);
        var plan = content.BuildExecutionPlan([]);

        Assert.Equal(prerequisiteJson, content.Prerequisites.Single().ProposalJson);
        Assert.Equal("original prerequisite", plan.Prerequisites.Single().Operations.Single().After!
            .Value.GetProperty("text").GetString());
    }

    [Fact]
    public void CandidateIdentityChangesWithProposalMaterialAtTheSameParserFingerprint()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalOne = FrozenProposalRevision.Create(Proposal(proposalId, Guid.NewGuid(), "first value"));
        var proposalTwo = FrozenProposalRevision.Create(Proposal(proposalId, Guid.NewGuid(), "second value"));
        var token = new BaselineToken("project", "sha256:" + new string('1', 64), "projection-v1",
            "2026-10-07T00:00:00Z", "sha256:" + new string('2', 64));
        var anchorDigest = "sha256:" + new string('3', 64);
        var effectDigest = "sha256:" + new string('4', 64);
        var sourceDigest = "sha256:" + new string('5', 64);
        var scope = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null);

        var one = CandidateEvidenceBuilder.ComputeCandidateIdentity(proposalOne, [], token, effectDigest,
            anchorDigest, sourceDigest, "sha256:" + new string('6', 64), "sha256:model", "sha256:parser", 6,
            1, scope, "sha256:judgments");
        var two = CandidateEvidenceBuilder.ComputeCandidateIdentity(proposalTwo, [], token, effectDigest,
            anchorDigest, sourceDigest, "sha256:" + new string('6', 64), "sha256:model", "sha256:parser", 6,
            1, scope, "sha256:judgments");

        Assert.NotEqual(one, two);
    }

    [Fact]
    public void CandidateReadbackMustMatchThePublishedDryRunAnchorAndEffectDigest()
    {
        var effectDigest = "sha256:" + new string('4', 64);
        var intentDigest = "sha256:" + new string('7', 64);
        var anchor = new BoundDryRunAnchor(intentDigest, "sha256:" + new string('8', 64), effectDigest,
            "1.0.0.0", "1.0.0.0", "projection-v1", "20261007T000000Z");
        var dryRun = new DryRun(intentDigest, "note", [], effectDigest, anchor);
        var expected = JsonSerializer.Serialize(new
        {
            intentDigest,
            baselineNote = "note",
            expectedEffects = Array.Empty<object>(),
            effectDigest,
            anchor,
        }, SIL.Motif.Contract.MotifJson.CreateOptions());

        CandidateEvidenceBuilder.VerifyReconstructedDryRun(expected, dryRun);
        var rerun = dryRun with { Anchor = anchor with { DryRunAtUtc = "20261007T000001Z" } };
        Assert.Equal(anchor, CandidateEvidenceBuilder.VerifyReconstructedDryRun(expected, rerun));

        var changedAnchor = anchor with { FootprintDigest = "sha256:" + new string('9', 64) };
        var changed = dryRun with { Anchor = changedAnchor };
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceBuilder.VerifyReconstructedDryRun(expected, changed));
        var changedEffect = dryRun with { EffectDigest = "sha256:" + new string('a', 64) };
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceBuilder.VerifyReconstructedDryRun(expected, changedEffect));
    }

    [Fact]
    public void DeletedApprovedAnalysisIsInconclusiveUntilAnExplicitMappingExists()
    {
        var approved = new ParsimonyApprovedAnalysisTuple("wordform-guid", "analysis-guid",
            "sha256:" + new string('a', 64));

        var preservation = CandidateEvidenceBuilder.CompareApprovedAnalyses([approved], []);

        Assert.Equal("inconclusive", preservation.Status);
        Assert.Equal(1, preservation.BaselineCount);
        Assert.Equal(0, preservation.PreservedCount);
        Assert.Equal(approved, Assert.Single(preservation.UnmatchedBaselineTuples));
    }

    [Fact]
    public async Task CandidateFactsOmitSnapshotStayOnTheLeasePathAndHardLinkTheBaseline()
    {
        var publishedDigestBefore = DigestDirectory(_publishedRoot);
        var liveDigestBefore = DigestFile(_project.FullFwDataPath);
        var stagingRoot = BaselineScratchFactory.StagingRootFor(Path.Combine(_root, "baselines"));

        var observedHardLink = 0;
        var previousHook = TextWordsProjectionBuilder.BeforeOccurrenceRead.Value;
        TextWordsProjectionBuilder.BeforeOccurrenceRead.Value = () =>
        {
            if (Directory.Exists(stagingRoot) &&
                SIL.Motif.Host.Platform.FileIdentity.Read(_publishedFwDataPath) is { LinkCount: > 1 })
                Volatile.Write(ref observedHardLink, 1);
            previousHook?.Invoke();
        };
        try
        {
        var proposalJson = DisableProhibitionProposal(_prohibitionGuid);
        var source = DryRunSourceBinding.Capture(_token, _publishedRoot, _publishedFwDataPath);
        var dryRunInput = new DryRunJobInput(DryRunJobInput.CurrentSchemaVersion,
            StoredProposalRevision.Save(_database, proposalJson), [], source);
        var dryRunJob = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey,
            ProjectJobHandlers.DryRunKind, JsonSerializer.Serialize(dryRunInput,
                SIL.Motif.Contract.MotifJson.CreateOptions()), "2026-10-07T00:00:00Z");
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var loader = new FwDataProjectLoader();
        var scratchFactory = new BaselineScratchFactory(loader);
        var dryRunHandler = new DryRunJobHandler(_baselines, new ProposalRepository(_database), lanes,
            _ => null,
            (path, _) =>
            {
                var scratch = scratchFactory.OpenSingleUse(path);
                var applied = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((applied, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));
        var dryRunClaim = DryRunJobTestHarness.Claim(_jobs, dryRunJob.JobId);
        var completedDryRun = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, dryRunHandler,
            dryRunClaim, _project);
        Assert.Equal(JobStatus.CompletedDryRunOnly, completedDryRun.Status);

        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser-" + Guid.NewGuid().ToString("N")));
        FakeParser.WriteFactsFixture(parserPath, FactsFixture(disableChangedRule: false));
        FakeParser.WriteCandidateFactsFixture(parserPath, FactsFixture(disableChangedRule: true));
        var captured = new List<PanGlossRequest.GrammarHealth>();
        var checkedFactsPaths = new List<string>();
        var ramRoot = Path.Combine(_root, "ram-scratch");
        Directory.CreateDirectory(ramRoot);
        var workerRoot = Path.Combine(_root, "worker-ram");
        using var ram = RamScratch.Use(ramRoot, capBytes: 64L * 1024 * 1024);
        using var invoker = new PanGlossInvoker(parserPath);
        var capturingInvoker = new FactsCapturingInvoker(invoker, captured);
        var checks = new EvidenceBundleChecks(
            path =>
            {
                lock (checkedFactsPaths) checkedFactsPaths.Add(path);
                ParsimonyFactsIntegrity.Verify(path);
            },
            (facts, evidence, inputs) => new ParsimonyQuerySession(facts, evidence, inputs));
        var builder = new ParsimonyCandidateEvidenceBuilder(_database, _projectKey, _project,
            new RunnerOptions { Root = workerRoot, ParserPath = parserPath },
            capturingInvoker, lanes, checks, FileDigestCache.Shared);
        var scope = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null);
        var candidateInput = new ParsimonyCandidateJobInput(ParsimonyCandidateJobInput.CurrentSchemaVersion,
            dryRunJob.JobId, "P-adhoc-duplicate", scope);
        var candidateJob = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey,
            ParsimonyCandidateEvidenceBuilder.JobKind,
            JsonSerializer.Serialize(candidateInput, SIL.Motif.Contract.MotifJson.CreateOptions()),
            "2026-10-07T00:01:00Z");
        var candidateClaim = Claim(candidateJob.JobId);

        var outcome = await builder.RunAsync(candidateClaim, CancellationToken.None);

        var completed = Assert.IsType<JobOutcome>(outcome);
        Assert.True(completed.Status == JobStatus.Completed, completed.ResultJson);
        Assert.Equal(2, captured.Count);
        Assert.All(captured, request =>
        {
            Assert.Null(request.SnapshotPath);
            Assert.True(request.FactsLight);
        });
        var baselineRequest = Assert.Single(captured, request =>
            JsonAssert.Has(request.FactsContextJson!, "inputKind", "baseline"));
        var candidateRequest = Assert.Single(captured, request =>
            JsonAssert.Has(request.FactsContextJson!, "inputKind", "proposal-dry-run"));
        Assert.Equal(Path.GetFullPath(_publishedFwDataPath), Path.GetFullPath(baselineRequest.GrammarPath));
        Assert.NotEqual(Path.GetFullPath(_publishedFwDataPath), Path.GetFullPath(candidateRequest.GrammarPath));
        Assert.Equal(2, checkedFactsPaths.Count);
        Assert.All(checkedFactsPaths, path =>
        {
            Assert.StartsWith(Path.GetFullPath(ramRoot), Path.GetFullPath(path), StringComparison.Ordinal);
            Assert.False(File.Exists(path));
        });
        Assert.Equal(1, Volatile.Read(ref observedHardLink));
        Assert.Equal(1u, SIL.Motif.Host.Platform.FileIdentity.Read(_publishedFwDataPath)!.Value.LinkCount);
        Assert.False(Directory.Exists(stagingRoot));
        Assert.False(Directory.Exists(ramRoot));
        Assert.False(Directory.Exists(workerRoot));
        AssertNoBundleState(workerRoot);
        Assert.Equal(publishedDigestBefore, DigestDirectory(_publishedRoot));
        Assert.Equal(liveDigestBefore, DigestFile(_project.FullFwDataPath));
        }
        finally
        {
            TextWordsProjectionBuilder.BeforeOccurrenceRead.Value = previousHook;
        }
    }

    [Fact]
    public async Task CandidateFactsAndEvidenceUseTheFrozenDisabledProhibitionAndKeepTheBaselineUnchanged()
    {
        var sourceDigest = DigestDirectory(_publishedRoot);
        var liveDigest = DigestFile(_project.FullFwDataPath);
        var captureRoot = Path.Combine(_root, "captured-ephemeral");
        var captureChecks = EvidenceBundleChecks.Create() with
        {
            BeforeFactsDiscard = (facts, evidenceDir) =>
            {
                var evidence = Path.Combine(evidenceDir, "evidence.sqlite");
                var kind = ReadText(evidence, "SELECT input_kind FROM artifact_metadata WHERE singleton=1;");
                var sideDir = Path.Combine(captureRoot, kind);
                Directory.CreateDirectory(sideDir);
                File.Copy(facts, Path.Combine(sideDir, "grammar-facts.sqlite"), overwrite: true);
                File.Copy(evidence, Path.Combine(sideDir, "evidence.sqlite"), overwrite: true);
            },
        };
        var (outcome, candidateClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            checks: captureChecks);

        var completed = Assert.IsType<JobOutcome>(outcome);
        Assert.True(completed.Status == JobStatus.Completed, completed.ResultJson);
        candidateClaim.Transition(completed.Status, completed.Category, completed.ResultJson);
        var response = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(completed.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal("baseline", response.Before.Inputs.InputKind);
        Assert.Equal("candidate", response.After.Inputs.InputKind);
        Assert.Null(response.Before.DispositionProjection);
        Assert.Null(response.After.DispositionProjection);
        Assert.Contains(response.StageTimings!, t => t is { Stage: "facts", Side: "candidate" });
        Assert.Equal("total", response.StageTimings![^1].Stage);
        Assert.NotEqual(response.Before.Inputs.ModelFingerprint, response.After.Inputs.ModelFingerprint);
        Assert.NotEqual(response.Before.Inputs.Evidence.Sha256, response.After.Inputs.Evidence.Sha256);
        Assert.Contains(response.FindingChanges, item => item.Change is "evidence-changed" or "removed");
        Assert.Equal("preserved", response.ApprovedAnalysisPreservation.Status);
        AssertNoBundleState(Path.Combine(_root, "worker"));

        var beforeFacts = Path.Combine(captureRoot, "baseline", "grammar-facts.sqlite");
        var beforeEvidence = Path.Combine(captureRoot, "baseline", "evidence.sqlite");
        var afterFacts = Path.Combine(captureRoot, "candidate", "grammar-facts.sqlite");
        var afterEvidence = Path.Combine(captureRoot, "candidate", "evidence.sqlite");
        Assert.Equal("0", ReadText(beforeFacts,
            $"SELECT disabled FROM adhoc_prohibition WHERE prohibition_guid='{_prohibitionGuid:D}';"));
        Assert.Equal("1", ReadText(afterFacts,
            $"SELECT disabled FROM adhoc_prohibition WHERE prohibition_guid='{_prohibitionGuid:D}';"));
        Assert.Equal("complete", ReadText(beforeFacts,
            "SELECT status FROM artifact_section WHERE section='adhoc_groups';"));
        Assert.Equal("complete", ReadText(afterFacts,
            "SELECT status FROM artifact_section WHERE section='adhoc_groups';"));
        Assert.Equal("one authored group rationale", ReadText(beforeFacts,
            "SELECT text FROM adhoc_group_text WHERE group_guid=" +
            "'40000000-0000-0000-0000-000000000001' AND field='description' AND writing_system='qaa';"));
        Assert.Equal("3", ReadText(beforeFacts, "SELECT COUNT(*) FROM adhoc_group_member;"));
        Assert.Equal("baseline", ReadText(beforeEvidence,
            "SELECT input_kind FROM artifact_metadata WHERE singleton=1;"));
        Assert.Equal("candidate", ReadText(afterEvidence,
            "SELECT input_kind FROM artifact_metadata WHERE singleton=1;"));
        Assert.Equal(sourceDigest, DigestDirectory(_publishedRoot));
        Assert.Equal(liveDigest, DigestFile(_project.FullFwDataPath));
        Assert.DoesNotContain("batch", FakeParser.Invocations(parserPath));
    }

    [Fact]
    public async Task ReplacingTheParserDuringTheComparisonRefuses()
    {
        // Windows cannot replace the executable while the baseline parser still maps it.
        var (outcome, _, parserPath) = await RunCandidateAsync((invoker, path) =>
            new ParserReplacingInvoker(invoker, path), serialSides: true);

        var failed = Assert.IsType<JobOutcome>(outcome);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Contains("PanGloss changed during the comparison", failed.ResultJson, StringComparison.Ordinal);
        Assert.Contains("grammar-health", FakeParser.Invocations(parserPath));
    }

    [Fact]
    public async Task ACommittedTrialIsASourceThatReadsAsItsDryRunDoes()
    {
        ParsimonyCandidateSource? fromDryRun = null;
        ParsimonyCandidateSource? fromTrial = null;
        JobRecord? trialJob = null;
        var (outcome, _, _) = await RunCandidateAsync((invoker, _) => invoker, sourceOf: (dryRun, json) =>
        {
            trialJob = CompleteTrial(dryRun.DryRunJson!, json, JobStatus.Completed);
            fromDryRun = ParsimonyCandidateSource.Read(_database, dryRun.JobId);
            fromTrial = ParsimonyCandidateSource.Read(_database, trialJob.JobId);
            return trialJob;
        });

        Assert.Equal(fromDryRun!.DryRunInput.Proposal, fromTrial!.DryRunInput.Proposal);
        Assert.Equal(fromDryRun.DryRunInput.Prerequisites, fromTrial.DryRunInput.Prerequisites);
        Assert.Equal(fromDryRun.Source, fromTrial.Source);
        Assert.Equal(fromDryRun.PublishedDryRunJson, fromTrial.PublishedDryRunJson);
        var completed = Assert.IsType<JobOutcome>(outcome);
        Assert.True(completed.Status == JobStatus.Completed, completed.ResultJson);
        var response = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(completed.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(trialJob!.JobId, response.Candidate.DryRunJobId);
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var snapshot = QuerySnapshotStore.Read(connection, transaction);
            Assert.NotNull(snapshot);
            Assert.Equal(trialJob.JobId, snapshot.TrialId);
            Assert.Equal(response.After.Inputs.BundleId, snapshot.BundleId);
            Assert.Equal(response.After.Inputs.ModelFingerprint, snapshot.GrammarHash);
        }
        using var published = JsonDocument.Parse(fromTrial.PublishedDryRunJson);
        Assert.Equal(published.RootElement.GetProperty("effectDigest").GetString(),
            response.Candidate.DryRunEffectDigest);
    }

    [Theory]
    [InlineData(JobStatus.CompletedWithAssessmentFailure)]
    [InlineData(JobStatus.Failed)]
    public void ATrialThatDidNotCommitIsNotASource(JobStatus status)
    {
        var trial = CompleteTrial("{}", DisableProhibitionProposal(_prohibitionGuid), status);

        Assert.Null(ParsimonyCandidateSource.Read(_database, trial.JobId));
    }

    [Fact]
    public void ACommittedTrialIsNotASourceOnceTheBaselineIsNoLongerCurrent()
    {
        var trial = CompleteTrial("{}", DisableProhibitionProposal(_prohibitionGuid),
            JobStatus.Completed, new BaselineToken("candidate-evidence-project", "sha256:" + new string('3', 64),
                "projection-v1", "2026-10-08T00:00:00Z", "sha256:" + new string('4', 64)));

        var exception = Assert.Throws<InvalidDataException>(() => ParsimonyCandidateSource.Read(_database, trial.JobId));
        Assert.Contains("Baseline changed", exception.Message, StringComparison.Ordinal);
    }

    private JobRecord CompleteTrial(string publishedDryRunJson, string proposalJson, JobStatus status,
        BaselineToken? measured = null)
    {
        var options = SIL.Motif.Contract.MotifJson.CreateOptions();
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ["word"], false, []);
        var trial = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey, "trial",
            JsonSerializer.Serialize(input, options), "2026-10-07T00:00:30Z");
        var claim = Claim(trial.JobId);
        claim.PublishDryRun(publishedDryRunJson);
        var result = JsonSerializer.Serialize(new
        {
            baselineToken = measured ?? _token,
            assessmentIds = Array.Empty<string>(),
            allWords = false,
        }, options);
        claim.Transition(status, status == JobStatus.Failed ? JobFailureCategory.Unknown : JobFailureCategory.None,
            result);
        return _jobs.Get(trial.JobId)!;
    }

    [Fact]
    public async Task CandidateFactsLeftWaitingByBusySlotsFailAsSlotsBusy()
    {
        var (outcome, _, _) = await RunCandidateAsync((invoker, _) => new BusyFactsInvoker(invoker));

        Assert.Equal((JobStatus.Failed, JobFailureCategory.SlotsBusy), (outcome!.Status, outcome.Category));
        Assert.Contains("pangloss.slots-busy", outcome.ResultJson, StringComparison.Ordinal);
    }

    private sealed class BusyFactsInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public string? ExecutablePath => inner.ExecutablePath;
        public string? ReadExecutableVersion() => inner.ReadExecutableVersion();

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null) =>
            request is PanGlossRequest.GrammarHealth
                ? Task.FromResult<PanGlossOutcome>(
                    new PanGlossOutcome.Unavailable("The slots stayed busy.") { SlotsBusy = true })
                : inner.RunAsync(request, label, cancellationToken, wallClockCap);
    }

    private async Task<(JobOutcome? Outcome, ClaimedJob Claim, string ParserPath)> RunCandidateAsync(
        Func<PanGlossInvoker, string, IPanGlossInvoker> wrapInvoker, string? proposalText = null,
        Func<JobRecord, string, JobRecord>? sourceOf = null, bool baselineReportFirst = false,
        IReadOnlyList<string>? groupMeasureIds = null, string? existingParserPath = null,
        ParsimonyScopeBinding? candidateScope = null, SIL.Motif.Contract.Retirement.RetirementExpectationTranslation? translation = null,
        bool serialSides = false, EvidenceBundleChecks? checks = null)
    {
        var proposalJson = proposalText ?? DisableProhibitionProposal(_prohibitionGuid);
        var source = DryRunSourceBinding.Capture(_token, _publishedRoot, _publishedFwDataPath);
        var dryRunInput = new DryRunJobInput(DryRunJobInput.CurrentSchemaVersion,
            StoredProposalRevision.Save(_database, proposalJson), [], source);
        var dryRunJob = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey,
            ProjectJobHandlers.DryRunKind, JsonSerializer.Serialize(dryRunInput,
                SIL.Motif.Contract.MotifJson.CreateOptions()), "2026-10-07T00:00:00Z");
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var loader = new FwDataProjectLoader();
        var scratchFactory = new BaselineScratchFactory(loader);
        var dryRunHandler = new DryRunJobHandler(_baselines, new ProposalRepository(_database), lanes,
            _ => null,
            (path, _) =>
            {
                var scratch = scratchFactory.OpenSingleUse(path);
                var applied = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((applied, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));
        var dryRunClaim = DryRunJobTestHarness.Claim(_jobs, dryRunJob.JobId);
        var completedDryRun = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, dryRunHandler,
            dryRunClaim, _project);
        Assert.Equal(JobStatus.CompletedDryRunOnly, completedDryRun.Status);

        var parserPath = existingParserPath;
        if (parserPath is null)
        {
            parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser-" + Guid.NewGuid().ToString("N")));
            FakeParser.WriteFactsFixture(parserPath, FactsFixture(disableChangedRule: false));
            FakeParser.WriteCandidateFactsFixture(parserPath, FactsFixture(disableChangedRule: true));
        }
        using var invoker = new PanGlossInvoker(parserPath);
        var scope = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null);
        if (baselineReportFirst) await RunBaselineReportAsync(invoker, parserPath, scope, groupMeasureIds);
        scope = candidateScope ?? scope;
        _invocationsBeforeCandidate = FakeParser.Invocations(parserPath).Count;
        var sourceJob = sourceOf is null ? dryRunJob : sourceOf(_jobs.Get(dryRunJob.JobId)!, proposalJson);
        var candidateInput = new ParsimonyCandidateJobInput(ParsimonyCandidateJobInput.CurrentSchemaVersion,
            sourceJob.JobId, groupMeasureIds?[0] ?? "P-adhoc-duplicate", scope,
            RetirementExpectationTranslation: translation, MeasureIds: groupMeasureIds);
        var candidateJob = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey,
            ParsimonyCandidateEvidenceBuilder.JobKind,
            JsonSerializer.Serialize(candidateInput, SIL.Motif.Contract.MotifJson.CreateOptions()),
            "2026-10-07T00:01:00Z");
        var candidateClaim = Claim(candidateJob.JobId);
        var handler = checks is null
            ? RetainedFacts.Builder(_database, _projectKey, _project,
                new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath },
                wrapInvoker(invoker, parserPath), lanes)
            : new ParsimonyCandidateEvidenceBuilder(_database, _projectKey, _project,
                new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath },
                wrapInvoker(invoker, parserPath), lanes, checks, FileDigestCache.Shared);

        handler.RunSidesInSequence = serialSides;
        var outcome = await handler.RunAsync(candidateClaim, CancellationToken.None);
        return (outcome, candidateClaim, parserPath);
    }

    private int _invocationsBeforeCandidate;

    public static TheoryData<bool> BaselineSideStored => new() { false, true };

    [Theory]
    [MemberData(nameof(BaselineSideStored))]
    public async Task AGroupRunMeasuresEveryGroupMeasureOnBothSidesInOneCandidateBuild(bool baselineStored)
    {
        var group = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        Assert.True(group.Count > 1);

        var (outcome, claim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            baselineReportFirst: baselineStored, groupMeasureIds: group);

        var completed = Assert.IsType<JobOutcome>(outcome);
        Assert.True(completed.Status == JobStatus.Completed, completed.ResultJson);
        claim.Transition(completed.Status, completed.Category, completed.ResultJson);
        var response = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(completed.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(group[0], response.MeasureId);
        Assert.Equal(group.Skip(1), response.MoreMeasures!.Select(item => item.MeasureId));
        Assert.All(response.MoreMeasures!, item =>
        {
            Assert.NotEqual(item.Before.ReportId, item.After.ReportId);
            Assert.Equal(response.Before.Inputs.BundleId, item.Before.Inputs.BundleId);
            Assert.Equal(response.After.Inputs.BundleId, item.After.Inputs.BundleId);
            Assert.Null(item.Before.DispositionProjection);
        });
        Assert.Null(response.Before.DispositionProjection);
        var invocations = FakeParser.Invocations(parserPath).Skip(_invocationsBeforeCandidate)
            .Where(command => command != "describe").ToArray();
        if (baselineStored) Assert.Equal(["grammar-health"], invocations);
        else AssertBothSidesBuilt(invocations);
        AssertNoBundleState(Path.Combine(_root, "worker"));
    }

    [Fact]
    public void AGroupInputKeepsItsFirstMeasureAndRefusesUnknownOrRepeatedMeasures()
    {
        var group = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        var scope = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null);
        string Json(string measureId, IReadOnlyList<string> ids) => JsonSerializer.Serialize(
            new ParsimonyCandidateJobInput(ParsimonyCandidateJobInput.CurrentSchemaVersion, "job/x", measureId,
                scope, MeasureIds: ids), SIL.Motif.Contract.MotifJson.CreateOptions());

        Assert.Equal(group, ParsimonyCandidateJobInput.Parse(Json(group[0], group)).RunMeasureIds);
        var pinned = SIL.Motif.Worker.Jobs.JobParserPin.Stamp(Json(group[0], group), Environment.ProcessPath);
        Assert.Equal(group, ParsimonyCandidateJobInput.Parse(pinned).RunMeasureIds);
        Assert.Throws<InvalidDataException>(() => ParsimonyCandidateJobInput.Parse(Json(group[1], group)));
        Assert.Throws<InvalidDataException>(() => ParsimonyCandidateJobInput.Parse(Json(group[0], [group[0], group[0]])));
        Assert.Throws<InvalidDataException>(() => ParsimonyCandidateJobInput.Parse(Json(group[0], [group[0], "P-nope"])));
        Assert.Equal([group[0]], ParsimonyCandidateJobInput.Parse(JsonSerializer.Serialize(
            new ParsimonyCandidateJobInput(3, "job/x", group[0], scope),
            SIL.Motif.Contract.MotifJson.CreateOptions())).RunMeasureIds);
    }

    [Fact]
    public void AnInputStoredByAnEarlierAutomaticRunStillReads()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(
            new ParsimonyCandidateJobInput(ParsimonyCandidateJobInput.CurrentSchemaVersion, "job/x", "P-adhoc-duplicate",
                new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null)),
            SIL.Motif.Contract.MotifJson.CreateOptions()))!.AsObject();
        json["inputsKey"] = "{}";
        Assert.Equal("job/x", ParsimonyCandidateJobInput.Parse(json.ToJsonString()).DryRunJobId);

        json["unknown"] = "x";
        Assert.Throws<InvalidDataException>(() => ParsimonyCandidateJobInput.Parse(json.ToJsonString()));
    }

    private async Task RunBaselineReportAsync(PanGlossInvoker invoker, string parserPath, ParsimonyScopeBinding scope,
        IReadOnlyList<string>? groupMeasureIds)
    {
        var job = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey, ParsimonyJobHandler.JobKind,
            JsonSerializer.Serialize(groupMeasureIds is null ? new ParsimonyJobInput("P-adhoc-duplicate", scope)
                : new ParsimonyJobInput(ParsimonyAdmission.AllMeasures, scope, null, groupMeasureIds),
                SIL.Motif.Contract.MotifJson.CreateOptions()), "2026-10-07T00:00:30Z");
        var claim = Claim(job.JobId);
        var handler = RetainedFacts.Handler(_database, _baselines, _projectKey, _project,
            new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath }, invoker);
        var outcome = await handler.RunAsync(claim, CancellationToken.None);
        Assert.True(outcome!.Status == JobStatus.Completed, outcome.ResultJson);
        claim.Transition(outcome.Status, outcome.Category, outcome.ResultJson);
    }

    [Fact]
    public async Task SidesBuiltAtTheSameTimeWriteTheSameReportsAsSidesBuiltInSequence()
    {
        var group = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (parallelOutcome, parallelClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, groupMeasureIds: group);
        var parallel = Assert.IsType<JobOutcome>(parallelOutcome);
        Assert.True(parallel.Status == JobStatus.Completed, parallel.ResultJson);
        parallelClaim.Transition(parallel.Status, parallel.Category, parallel.ResultJson);
        AssertBothSidesBuilt(CandidateCommands(parserPath));

        // A changed executable keeps the stored before side from being reused, so the second run builds both again.
        using (var stream = new FileStream(parserPath, FileMode.Append, FileAccess.Write)) stream.WriteByte(0);
        var (serialOutcome, serialClaim, _) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, groupMeasureIds: group, existingParserPath: parserPath, serialSides: true);
        var serial = Assert.IsType<JobOutcome>(serialOutcome);
        Assert.True(serial.Status == JobStatus.Completed, serial.ResultJson);
        serialClaim.Transition(serial.Status, serial.Category, serial.ResultJson);
        Assert.Equal(["grammar-health", "grammar-health"], CandidateCommands(parserPath));

        static string Normal(string answer) => System.Text.RegularExpressions.Regex.Replace(answer,
            "parsimony-bundle-[0-9a-f]{32}", "bundle");
        Assert.Equal(Normal(Answer(parallel.ResultJson!)), Normal(Answer(serial.ResultJson!)));
    }

    [Fact]
    public async Task ACandidateRunReusesABaselineReportAndStripsItsDispositionProjection()
    {
        var (outcome, claim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            baselineReportFirst: true);

        var completed = Assert.IsType<JobOutcome>(outcome);
        Assert.True(completed.Status == JobStatus.Completed, completed.ResultJson);
        claim.Transition(completed.Status, completed.Category, completed.ResultJson);
        Assert.Equal(["grammar-health"], FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));
        var response = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(completed.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal("baseline", response.Before.Inputs.InputKind);
        Assert.Equal("candidate", response.After.Inputs.InputKind);
        Assert.Null(response.Before.DispositionProjection);
        var stored = new ReportRepository(_database).Get(response.Before.ReportId)!;
        var storedResponse = JsonSerializer.Deserialize<ParsimonyReportResponse>(stored.ReportJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.NotNull(storedResponse.DispositionProjection);
        Assert.Contains(response.FindingChanges, item => item.Change is "evidence-changed" or "removed");
        AssertNoBundleState(Path.Combine(_root, "worker"));
    }

    [Fact]
    public async Task ACandidateRunSkipsABaselineReportMissingRequiredFields()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, baselineReportFirst: true);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        Assert.True(first.Status == JobStatus.Completed, first.ResultJson);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var firstResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(first.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;

        // Remove joinQuality from the stored Report so reuse skips it.
        using (var connection = _database.OpenConnection())
        {
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT ReportJson FROM Reports WHERE ReportId = $id;";
            read.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            var storedJson = (string)read.ExecuteScalar()!;
            var node = System.Text.Json.Nodes.JsonNode.Parse(storedJson)!.AsObject();
            node.Remove("joinQuality");
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Reports SET ReportJson = $json WHERE ReportId = $id;";
            update.Parameters.AddWithValue("$json", node.ToJsonString());
            update.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            update.ExecuteNonQuery();
        }

        var (secondOutcome, secondClaim, _) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, existingParserPath: parserPath);
        var second = Assert.IsType<JobOutcome>(secondOutcome);
        Assert.True(second.Status == JobStatus.Completed, second.ResultJson);
        secondClaim.Transition(second.Status, second.Category, second.ResultJson);

        AssertBothSidesBuilt(FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));
        var secondResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(second.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.NotEqual(firstResponse.Before.ReportId, secondResponse.Before.ReportId);
        Assert.NotNull(secondResponse.Before.JoinQuality);
        AssertNoBundleState(Path.Combine(_root, "worker"));
    }

    [Fact]
    public async Task TheCandidateBuildsBothSidesWhenNoBaselineSideIsStored()
    {
        var (outcome, _, parserPath) = await RunCandidateAsync((invoker, _) => invoker);

        Assert.Equal(JobStatus.Completed, Assert.IsType<JobOutcome>(outcome).Status);
        AssertBothSidesBuilt(FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));
    }

    [Fact]
    public async Task ASecondRunOnTheSameBaselineReusesTheFirstRunsBeforeSideAndAnswersByteForByteTheSame()
    {
        var group = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, groupMeasureIds: group);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        Assert.True(first.Status == JobStatus.Completed, first.ResultJson);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        AssertBothSidesBuilt(FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));

        var (secondOutcome, secondClaim, _) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, groupMeasureIds: group, existingParserPath: parserPath);
        var second = Assert.IsType<JobOutcome>(secondOutcome);
        Assert.True(second.Status == JobStatus.Completed, second.ResultJson);
        secondClaim.Transition(second.Status, second.Category, second.ResultJson);

        Assert.Equal(["grammar-health"], FakeParser.Invocations(parserPath).Skip(_invocationsBeforeCandidate)
            .Where(command => command != "describe"));
        Assert.Equal(Answer(first.ResultJson!), Answer(second.ResultJson!));
        AssertNoBundleState(Path.Combine(_root, "worker"));
    }

    [Fact]
    public async Task ASecondRunDoesNotReuseABaselineReportWrittenBeforeEvidenceObjects()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        Assert.True(first.Status == JobStatus.Completed, first.ResultJson);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var firstResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(first.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.NotEmpty(firstResponse.Before.Findings);

        // Rewrite the stored Baseline Report to the pre-change evidenceRefs shape (null EvidenceObjects on read).
        using (var connection = _database.OpenConnection())
        {
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT ReportJson FROM Reports WHERE ReportId = $id;";
            read.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            var storedJson = (string)read.ExecuteScalar()!;
            var node = System.Text.Json.Nodes.JsonNode.Parse(storedJson)!.AsObject();
            foreach (var item in node["findings"]!.AsArray())
            {
                var finding = item!.AsObject();
                finding.Remove("evidenceObjects");
                finding["evidenceRefs"] = new System.Text.Json.Nodes.JsonArray();
            }
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Reports SET ReportJson = $json WHERE ReportId = $id;";
            update.Parameters.AddWithValue("$json", node.ToJsonString());
            update.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            update.ExecuteNonQuery();
        }

        var (secondOutcome, secondClaim, _) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, existingParserPath: parserPath);
        var second = Assert.IsType<JobOutcome>(secondOutcome);
        Assert.True(second.Status == JobStatus.Completed, second.ResultJson);
        secondClaim.Transition(second.Status, second.Category, second.ResultJson);

        AssertBothSidesBuilt(FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));
        var secondResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(second.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.NotEqual(firstResponse.Before.ReportId, secondResponse.Before.ReportId);
        Assert.All(secondResponse.Before.Findings, finding => Assert.NotNull(finding.EvidenceObjects));
    }

    [Fact]
    public async Task ASecondRunDoesNotReuseABaselineReportWhoseDispositionProjectionHasLegacyEvidenceRefs()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        Assert.True(first.Status == JobStatus.Completed, first.ResultJson);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var firstResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(first.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.NotEmpty(firstResponse.Before.Findings);

        // Keep top-level findings empty while placing a legacy evidenceRefs finding inside dispositionProjection.
        using (var connection = _database.OpenConnection())
        {
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT ReportJson FROM Reports WHERE ReportId = $id;";
            read.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            var storedJson = (string)read.ExecuteScalar()!;
            var node = System.Text.Json.Nodes.JsonNode.Parse(storedJson)!.AsObject();
            var legacyFinding = node["findings"]![0]!.DeepClone().AsObject();
            legacyFinding.Remove("evidenceObjects");
            legacyFinding["evidenceRefs"] = new System.Text.Json.Nodes.JsonArray();
            node["findings"] = new System.Text.Json.Nodes.JsonArray();
            node["dispositionProjection"] = new System.Text.Json.Nodes.JsonObject
            {
                ["bundleId"] = firstResponse.Before.Inputs.BundleId,
                ["reportId"] = firstResponse.Before.ReportId,
                ["sourceProjectId"] = firstResponse.Before.Inputs.BaselineToken.ProjectIdentity,
                ["judgmentProjectionDigest"] = "sha256:" + new string('b', 64),
                ["activeCount"] = 1,
                ["suppressedCount"] = 0,
                ["resurfacedCount"] = 0,
                ["unresolvedJudgmentCount"] = 0,
                ["findings"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["reportId"] = firstResponse.Before.ReportId,
                    ["baselineBundleId"] = firstResponse.Before.Inputs.BundleId,
                    ["state"] = "active",
                    ["finding"] = legacyFinding,
                }),
                ["history"] = new System.Text.Json.Nodes.JsonArray(),
                ["unresolved"] = new System.Text.Json.Nodes.JsonArray(),
            };
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Reports SET ReportJson = $json WHERE ReportId = $id;";
            update.Parameters.AddWithValue("$json", node.ToJsonString());
            update.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            update.ExecuteNonQuery();
        }

        var (secondOutcome, secondClaim, _) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, existingParserPath: parserPath);
        var second = Assert.IsType<JobOutcome>(secondOutcome);
        Assert.True(second.Status == JobStatus.Completed, second.ResultJson);
        secondClaim.Transition(second.Status, second.Category, second.ResultJson);

        AssertBothSidesBuilt(FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));
        var secondResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(second.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.NotEqual(firstResponse.Before.ReportId, secondResponse.Before.ReportId);
        Assert.All(secondResponse.Before.Findings, finding => Assert.NotNull(finding.EvidenceObjects));
    }

    [Fact]
    public async Task ASecondRunBuildsBothSidesAgainWhenThePanGlossExecutableHasChanged()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        using (var stream = new FileStream(parserPath, FileMode.Append, FileAccess.Write)) stream.WriteByte(0);

        var (secondOutcome, _, _) = await RunCandidateAsync((invoker, _) => invoker, proposalText: proposal,
            existingParserPath: parserPath);

        Assert.Equal(JobStatus.Completed, Assert.IsType<JobOutcome>(secondOutcome).Status);
        AssertBothSidesBuilt(FakeParser.Invocations(parserPath)
            .Skip(_invocationsBeforeCandidate).Where(command => command != "describe"));
    }

    [Fact]
    public async Task AStoredBaselineBundleJobFinishesWithoutRunning()
    {
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser-" + Guid.NewGuid().ToString("N")));
        var ids = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        var input = new ParsimonyJobInput(ids[0],
            new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null), null, ids,
            "baseline-bundle:0123456789abcdef");
        var job = _jobs.Create(CanonicalId.Mint("job/").Value, _projectKey, ParsimonyJobHandler.JobKind,
            JsonSerializer.Serialize(input, SIL.Motif.Contract.MotifJson.CreateOptions()), "2026-10-07T00:00:00Z");
        using var invoker = new PanGlossInvoker(parserPath);
        var handler = RetainedFacts.Handler(_database, _baselines, _projectKey, _project,
            new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath }, invoker);

        var outcome = await handler.RunAsync(Claim(job.JobId), CancellationToken.None);

        Assert.Equal(JobStatus.Completed, outcome!.Status);
        Assert.Contains("no longer builds", outcome.ResultJson, StringComparison.Ordinal);
        Assert.Empty(FakeParser.Invocations(parserPath));
    }

    [Fact]
    public async Task ACaptureQueuesTheSummaryOnlyAfterItCompletes()
    {
        var queued = 0;
        var duringCapture = -1;
        var handler = ProjectJobHandlers.WithBaselineSummaryAfter(
            (_, _) => { duringCapture = queued; return Task.FromResult<JobOutcome?>(new JobOutcome(JobStatus.Completed)); },
            () => queued++);

        await handler(null!, CancellationToken.None);

        Assert.Equal((0, 1), (duringCapture, queued));
    }

    [Fact]
    public async Task AFailedCaptureQueuesNoSummary()
    {
        var queued = 0;
        var handler = ProjectJobHandlers.WithBaselineSummaryAfter(
            (_, _) => Task.FromResult<JobOutcome?>(new JobOutcome(JobStatus.Failed)), () => queued++);

        await handler(null!, CancellationToken.None);

        Assert.Equal(0, queued);
    }

    [Fact]
    public async Task AFailingSummaryEnqueueDoesNotFailTheCapture()
    {
        var expected = new JobOutcome(JobStatus.Completed);
        foreach (Exception failure in new Exception[]
                 { new InvalidOperationException("x"), new IOException("x"), new Microsoft.Data.Sqlite.SqliteException("x", 5) })
        {
            var handler = ProjectJobHandlers.WithBaselineSummaryAfter(
                (_, _) => Task.FromResult<JobOutcome?>(expected), () => throw failure);

            Assert.Same(expected, await handler(null!, CancellationToken.None));
        }
    }

    public static TheoryData<string, bool> SideFailures => new()
    {
        { "baseline-refused", false }, { "baseline-cancelled", false }, { "candidate-refused", false },
        { "baseline-refused", true }, { "baseline-cancelled", true }, { "candidate-refused", true },
    };

    [Theory]
    [MemberData(nameof(SideFailures))]
    public async Task AFailedOrCancelledSideEndsTheJobAsInSequenceAndLeavesNothingBehind(string failure, bool _)
    {
        var unobserved = new List<string>();
        // The event is process-wide, so only this test's own failures count.
        void Watch(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            var text = args.Exception.ToString();
            if (text.Contains("boom", StringComparison.Ordinal) || text.Contains(nameof(CandidateEvidenceBuilder), StringComparison.Ordinal))
                lock (unobserved) unobserved.Add(text);
        }
        TaskScheduler.UnobservedTaskException += Watch;
        try
        {
            var (concurrent, _, _) = await RunCandidateAsync((invoker, _) => new SideFailingInvoker(invoker, failure));
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            var (serial, _, _) = await RunCandidateAsync((invoker, _) => new SideFailingInvoker(invoker, failure),
                serialSides: true);

            Assert.NotEqual(JobStatus.Completed, concurrent!.Status);
            Assert.Equal(serial!.Status, concurrent.Status);
            Assert.Equal(serial.Category, concurrent.Category);
            Assert.Equal(serial.ResultJson, concurrent.ResultJson);
            AssertNoBundleState(Path.Combine(_root, "worker"));
            Assert.True(unobserved.Count == 0, string.Join("\n", unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Watch;
        }
    }

    // The two sides run at once, so only the multiset of commands is fixed, not their interleaving.
    private static void AssertBothSidesBuilt(IEnumerable<string> commands) =>
        Assert.Equal(["grammar-health", "grammar-health"], commands.Order(StringComparer.Ordinal));

    private string[] CandidateCommands(string parserPath) => [.. FakeParser.Invocations(parserPath)
        .Skip(_invocationsBeforeCandidate).Where(command => command != "describe")];

    [Fact]
    public async Task ASecondRunOnADifferentSelectionDoesNotReuseTheFirstRunsBeforeSide()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var selection = new ParsimonySelectionSnapshot("other", [], [], [], "sha256:" + new string('7', 64));

        var (secondOutcome, _, _) = await RunCandidateAsync((invoker, _) => invoker, proposalText: proposal,
            existingParserPath: parserPath,
            candidateScope: new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.DefaultSelection, selection));

        Assert.True(Assert.IsType<JobOutcome>(secondOutcome).Status == JobStatus.Completed);
        AssertBothSidesBuilt(CandidateCommands(parserPath));
    }

    [Fact]
    public async Task ABaselineJobDoesNotReuseTheBeforeSideACandidateJobBuilt()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var before = FakeParser.Invocations(parserPath).Count;

        using var invoker = new PanGlossInvoker(parserPath);
        await RunBaselineReportAsync(invoker, parserPath,
            new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null), null);

        Assert.Equal(["grammar-health"], FakeParser.Invocations(parserPath).Skip(before)
            .Where(command => command != "describe"));
    }

    [Fact]
    public async Task ASecondRunRebuildsWhenTheStoredBeforeSideIsCorrupt()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var firstResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(first.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        using (var connection = _database.OpenConnection())
        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE Reports SET ReportJson = '{corrupt' WHERE ReportId = $id;";
            update.Parameters.AddWithValue("$id", firstResponse.Before.ReportId);
            update.ExecuteNonQuery();
        }

        var (secondOutcome, _, _) = await RunCandidateAsync((invoker, _) => invoker, proposalText: proposal,
            existingParserPath: parserPath);

        Assert.True(Assert.IsType<JobOutcome>(secondOutcome).Status == JobStatus.Completed);
        AssertBothSidesBuilt(CandidateCommands(parserPath));
        AssertNoBundleState(Path.Combine(_root, "worker"));
    }

    private void AssertNoBundleState(string workerRoot)
    {
        using var connection = _database.OpenConnection();
        foreach (var table in new[]
                 {
                     "ParsimonyBundles", "CurrentParsimonyBundles", "ParsimonyBuildClaims",
                     "ParsimonyBundleReferences", "ParsimonyReaderLeases",
                 })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table};";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        if (Directory.Exists(workerRoot))
            Assert.Empty(Directory.EnumerateFiles(workerRoot, "evidence.sqlite", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ARetirementTranslationJobBuildsBothSidesAndDoesNotReuseTheStoredBeforeSide()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal);
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);

        var (secondOutcome, _, _) = await RunCandidateAsync((invoker, _) => invoker, proposalText: proposal,
            existingParserPath: parserPath, translation: SampleRetirementTranslation());

        var second = Assert.IsType<JobOutcome>(secondOutcome);
        Assert.True(second.Status == JobStatus.Completed, second.ResultJson);
        AssertBothSidesBuilt(CandidateCommands(parserPath));
    }

    [Fact]
    public async Task APlainCandidateRunDoesNotReuseARetirementTranslationBeforeSide()
    {
        var proposal = DisableProhibitionProposal(_prohibitionGuid);
        var (firstOutcome, firstClaim, parserPath) = await RunCandidateAsync((invoker, _) => invoker,
            proposalText: proposal, translation: SampleRetirementTranslation());
        var first = Assert.IsType<JobOutcome>(firstOutcome);
        Assert.True(first.Status == JobStatus.Completed, first.ResultJson);
        firstClaim.Transition(first.Status, first.Category, first.ResultJson);
        var firstResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(first.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.NotNull(firstResponse.Before.Inputs.RetirementExpectationTranslation);

        var (secondOutcome, _, _) = await RunCandidateAsync((invoker, _) => invoker, proposalText: proposal,
            existingParserPath: parserPath);

        var second = Assert.IsType<JobOutcome>(secondOutcome);
        Assert.True(second.Status == JobStatus.Completed, second.ResultJson);
        AssertBothSidesBuilt(CandidateCommands(parserPath));
        var secondResponse = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(second.ResultJson!,
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Null(secondResponse.Before.Inputs.RetirementExpectationTranslation);
        Assert.NotEqual(firstResponse.Before.ReportId, secondResponse.Before.ReportId);
        AssertNoBundleState(Path.Combine(_root, "worker"));
    }

    private RetirementExpectationTranslation SampleRetirementTranslation()
    {
        var digest = "sha256:" + new string('3', 64);
        FrozenExpectationSet Frozen() => new(_token, digest, digest, "revision-1", [], [], []);
        var mappings = new[]
        {
            new RetirementExpectationMapping(CanonicalId.Mint("form/").Value, CanonicalId.Mint("msa/").Value, null,
                "stem", CanonicalId.Mint("form/").Value),
        };
        return new RetirementExpectationTranslation(Frozen(), Frozen(), mappings,
            [new RetirementBundleTextEffect(CanonicalId.Mint("bundle/").Value, new Dictionary<string, string>(),
                new Dictionary<string, string>())],
            RetirementExpectationTranslationCodec.ComputeMappingDigest(mappings), digest, digest, digest);
    }

    private static readonly HashSet<string> PerRun = new(
        ["reportId", "bundleId", "stageTimings", "dryRunJobId", "identitySha256", "candidate"],
        StringComparer.OrdinalIgnoreCase);

    // The before side, the changes and the after findings; the after digests carry a per-run identity.
    private static string Answer(string resultJson)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(resultJson)!.AsObject();
        var picked = new System.Text.Json.Nodes.JsonObject();
        foreach (var (name, value) in node)
        {
            if (name.Equals("before", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("findingChanges", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("approvedAnalysisPreservation", StringComparison.OrdinalIgnoreCase))
                picked[name] = value?.DeepClone();
            else if (name.Equals("after", StringComparison.OrdinalIgnoreCase))
                picked[name] = value!.AsObject().First(pair => pair.Key.Equals("findings",
                    StringComparison.OrdinalIgnoreCase)).Value?.DeepClone();
            else if (name.Equals("moreMeasures", StringComparison.OrdinalIgnoreCase) && value is not null)
                picked[name] = new System.Text.Json.Nodes.JsonArray([.. value.AsArray().Select(item =>
                    (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject(item!.AsObject()
                        .Where(pair => !pair.Key.Equals("after", StringComparison.OrdinalIgnoreCase))
                        .Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))))]);
        }
        Strip(picked);
        return picked.ToJsonString();

        static void Strip(System.Text.Json.Nodes.JsonNode? item)
        {
            if (item is System.Text.Json.Nodes.JsonObject map)
            {
                foreach (var name in map.Select(pair => pair.Key).Where(key => PerRun.Contains(key)).ToArray())
                    map.Remove(name);
                foreach (var child in map.Select(pair => pair.Value).ToArray()) Strip(child);
            }
            else if (item is System.Text.Json.Nodes.JsonArray list)
                foreach (var child in list) Strip(child);
        }
    }

    /// <summary>Fails or cancels the facts run for one side of the comparison.</summary>
    private sealed class FactsCapturingInvoker(PanGlossInvoker inner, List<PanGlossRequest.GrammarHealth> captured)
        : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.GrammarHealth health)
                lock (captured) captured.Add(health);
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    private sealed class SideFailingInvoker(PanGlossInvoker inner, string failure) : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.GrammarHealth facts)
            {
                var baseline = JsonAssert.Has(facts.FactsContextJson!, "inputKind", "baseline");
                if (failure == "baseline-refused" && baseline || failure == "candidate-refused" && !baseline)
                    return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Refused(1, "boom", "", "boom"));
                if (failure == "baseline-cancelled" && baseline)
                    return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Cancelled());
            }
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    private sealed class ParserReplacingInvoker(PanGlossInvoker inner, string parserPath) : IPanGlossInvoker
    {
        private int _factsRuns;

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.GrammarHealth && ++_factsRuns == 2)
            {
                var replacement = parserPath + ".replacement";
                File.Copy(parserPath, replacement);
                using (var stream = new FileStream(replacement, FileMode.Append, FileAccess.Write))
                    stream.WriteByte(0);
                File.Move(replacement, parserPath, overwrite: true);
            }
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    private static string Proposal(CanonicalId proposalId, Guid targetId, string text,
        IReadOnlyList<string>? requires = null)
    {
        var requiresJson = requires is null ? "" :
            "\"requires\": [" + string.Join(",", requires.Select(id => JsonSerializer.Serialize(id))) + "],";
        var operationId = CanonicalId.Mint("operation/").Value;
        var target = CanonicalId.FromGuid(targetId).Value;
        var textJson = JsonSerializer.Serialize(text);
        return $$"""
            {
              "contractVersions": {"lexical": "1.0"},
              "proposalId": "{{proposalId.Value}}",
              {{requiresJson}}
              "operations": [
                {
                  "operationId": "{{operationId}}",
                  "kind": "lexical/lexSense/setGloss",
                  "target": "{{target}}",
                  "after": {"ws": "en", "text": {{textJson}}}
                }
              ]
            }
            """;
    }

    private sealed record AdhocIds(Guid ProhibitionGuid);

    private Guid SeedAdhocProhibition(LcmCache cache)
    {
        Guid prohibitionGuid = default;
        var services = cache.ServiceLocator;
        var entries = services.GetInstance<ILexEntryRepository>();
        var first = entries.GetObject(_seed.FirstEntryId);
        var second = entries.GetObject(_seed.SecondEntryId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var prohibition = services.GetInstance<IMoAlloAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstAllomorphRA = first.LexemeFormOA;
            prohibition.RestOfAllosRS.Add(second.LexemeFormOA);
            prohibitionGuid = prohibition.Guid;
        });
        return prohibitionGuid;
    }

    private string DisableProhibitionProposal(Guid targetId)
    {
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var operationId = CanonicalId.Mint("operation/").Value;
        var target = CanonicalId.FromGuid(targetId).Value;
        return $$"""
            {
              "contractVersions": {"grammar": "1.0"},
              "proposalId": "{{proposalId}}",
              "operations": [
                {
                  "operationId": "{{operationId}}",
                  "kind": "grammar/moAdhocProhib/setDisabled",
                  "target": "{{target}}",
                  "after": {"value": true}
                }
              ]
            }
            """;
    }

    private object FactsFixture(bool disableChangedRule)
    {
        var primary = _seed.FirstLexemeFormId.ToString("D").ToLowerInvariant();
        var other = _seed.SecondLexemeFormId.ToString("D").ToLowerInvariant();
        var ids = new[] { _prohibitionGuid.ToString("D").ToLowerInvariant(),
            "30000000-0000-0000-0000-000000000001", "30000000-0000-0000-0000-000000000002" };
        return new
        {
            prohibitions = ids.Select((id, index) => new
            {
                prohibitionGuid = id,
                kind = "allomorph",
                disabled = index == 0 && disableChangedRule,
                adjacency = "somewhereToLeft",
                primaryGuid = primary,
                targetKind = "allomorph",
                others = new[] { new { targetGuid = other, targetKind = "allomorph" } },
                loaded = true,
                compacted = false,
            }).ToArray(),
            groups = new[]
            {
                new
                {
                    groupGuid = "40000000-0000-0000-0000-000000000001",
                    texts = new[]
                    {
                        new { field = "name", writingSystem = "qaa", text = "Fixture group" },
                        new
                        {
                            field = "description", writingSystem = "qaa", text = "one authored group rationale",
                        },
                    },
                    members = ids,
                },
            },
        };
    }

    private ClaimedJob Claim(string jobId)
    {
        var claimed = new JobClaims(_database).Claim(_projectKey, "candidate-evidence-test",
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow), TimeSpan.FromMinutes(5));
        Assert.NotNull(claimed);
        Assert.Equal(jobId, claimed.JobId);
        return new ClaimedJob(_jobs, claimed);
    }

    private static string ReadText(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static string DigestFile(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string DigestDirectory(string root) => string.Join("\n",
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/') + ":" + DigestFile(path)));
}
