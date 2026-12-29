using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// An agent's Apply (MCP, <c>--autonomous</c> or <c>MOTIF_AUTONOMOUS</c>) is refused a Proposal that holds approvals a person
/// staged and has not applied (issue 1223, item 1); a Proposal without them, and a person's Apply, are untouched.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class AgentApplyPersonApprovalsTests : ApplyPromotionGatingFixtureBase,
    IClassFixture<AgentApplyPersonApprovalsTests.SharedApprovalsFixture>
{
    private static readonly string ProposalId = CanonicalId.Mint("proposal/").Value;

    public sealed class SharedApprovalsFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-agent-approvals-shared-");
        private readonly string _workDir;
        private readonly string _baseSnapshotDir;
        private readonly string _withApprovalSnapshotDir;
        private readonly string _withoutApprovalSnapshotDir;
        private bool _baseReady;
        private string? _fwDataPath;
        private SeededText? _text;
        private string? _withApprovalProposalId;
        private string? _withoutApprovalProposalId;

        public SharedApprovalsFixture()
        {
            _workDir = Path.Combine(_root, "work");
            _baseSnapshotDir = Path.Combine(_root, "base-snapshot");
            _withApprovalSnapshotDir = Path.Combine(_root, "with-approval-snapshot");
            _withoutApprovalSnapshotDir = Path.Combine(_root, "without-approval-snapshot");
        }

        internal (string FwDataPath, SeededText Text) EnsureBase(PristineProjectFixture pristine)
        {
            if (!_baseReady)
            {
                TryDeleteDirectory(_workDir);
                var copiedPath = pristine.CopyProjectFile();
                var copiedDir = Path.GetDirectoryName(copiedPath)!;
                try
                {
                    CopyDirectory(copiedDir, _workDir);
                }
                finally
                {
                    TryDeleteDirectory(copiedDir);
                }

                var fwDataPath = Path.Combine(_workDir, Path.GetFileName(copiedPath));
                try
                {
                    SeededText text;
                    using (var cacheLease = ProjectApplyLease.TryAcquire(fwDataPath)!)
                    using (var cache = new FwDataProjectLoader().LoadCacheForWrite(fwDataPath, cacheLease))
                    {
                        text = SeededProject.SeedText(cache, pristine.Seed);
                        new FwDataProjectLoader().Save(cache);
                    }

                    WriteGateConfigurationAt(fwDataPath);
                    SnapshotDirectoryAtomic(_workDir, fwDataPath, _baseSnapshotDir);
                    _fwDataPath = fwDataPath;
                    _text = text;
                    _baseReady = true;
                }
                catch
                {
                    TryDeleteDirectory(_baseSnapshotDir);
                    QuiesceAllDatabases(_workDir);
                    TryDeleteDirectory(_workDir);
                    throw;
                }
            }

            return (_fwDataPath!, _text!);
        }

        internal void RestoreBase(PristineProjectFixture pristine)
        {
            _ = EnsureBase(pristine);
            RestoreDirectory(_baseSnapshotDir, _workDir);
        }

        internal string RestoreWithApproval(PristineProjectFixture pristine, Func<string> buildProposal)
        {
            _ = EnsureBase(pristine);
            if (_withApprovalProposalId is null)
            {
                RestoreDirectory(_baseSnapshotDir, _workDir);
                try
                {
                    var proposalId = buildProposal();
                    SnapshotDirectoryAtomic(_workDir, _fwDataPath!, _withApprovalSnapshotDir);
                    _withApprovalProposalId = proposalId;
                }
                catch
                {
                    TryDeleteDirectory(_withApprovalSnapshotDir);
                    throw;
                }
            }

            RestoreDirectory(_withApprovalSnapshotDir, _workDir);
            return _withApprovalProposalId;
        }

        internal string RestoreWithoutApproval(PristineProjectFixture pristine, Func<string> buildProposal)
        {
            _ = EnsureBase(pristine);
            if (_withoutApprovalProposalId is null)
            {
                RestoreDirectory(_baseSnapshotDir, _workDir);
                try
                {
                    var proposalId = buildProposal();
                    SnapshotDirectoryAtomic(_workDir, _fwDataPath!, _withoutApprovalSnapshotDir);
                    _withoutApprovalProposalId = proposalId;
                }
                catch
                {
                    TryDeleteDirectory(_withoutApprovalSnapshotDir);
                    throw;
                }
            }

            RestoreDirectory(_withoutApprovalSnapshotDir, _workDir);
            return _withoutApprovalProposalId;
        }

        private static void WriteGateConfigurationAt(string fwDataPath)
        {
            File.WriteAllText(Path.ChangeExtension(fwDataPath, ".motif.toml"),
                "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
            var rows = new[] { "alpha", "beta" }.Select(word => JsonSerializer.Serialize(new
            {
                caseId = "case-" + word, word, writingSystemId = "ws", source = new { citation = "Gold list" },
                expectationRefs = Array.Empty<string>(),
            }));
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(fwDataPath)!, "gold.jsonl"),
                new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }.Concat(rows));
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath));
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            StoreFiles.Quiesce(workStorePath);
            QuiesceAllDatabases(workDir);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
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

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var databasePath in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
            {
                try { StoreFiles.Quiesce(databasePath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    public AgentApplyPersonApprovalsTests(PristineProjectFixture pristine, SharedApprovalsFixture shared)
        : base(pristine.Seed, shared.EnsureBase(pristine).FwDataPath)
    {
        _pristine = pristine;
        _shared = shared;
        _text = shared.EnsureBase(pristine).Text;
    }

    private readonly PristineProjectFixture _pristine;
    private readonly SharedApprovalsFixture _shared;
    private readonly SeededText _text;

    private string RestoreBase()
    {
        _shared.RestoreBase(_pristine);
        return _fwDataPath;
    }

    // A person stages the disapproval of an approved analysis, a change to the default user's evaluation.
    private string ProposalWithPersonApproval() =>
        _shared.RestoreWithApproval(_pristine, () =>
        {
            var proposalId = FinalizeAndTrial("person-approval", draft => Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(
                _fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
                {
                    decision = "disapprove", analysis = CanonicalId.FromGuid(_text.ApprovedAnalysisId).Value,
                })), TestActors.Person).Succeeded));
            RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
            return proposalId;
        });

    private string ProposalWithoutApproval() =>
        _shared.RestoreWithoutApproval(_pristine, () =>
        {
            var proposalId = FinalizeAndTrial("no-approval", "agent applies this gloss");
            RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
            return proposalId;
        });

    private CommandOutcome<ApplyPendingResult> Apply(string proposalId, Actor actor) =>
        PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, actor, new ApplyAttribution("Apply"), NoTrial: true));

    private static void AssertRefusedForThePerson(CommandOutcome<ApplyPendingResult> result, string proposalId)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal!.Code);
        Assert.Contains(proposalId, result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Evaluations", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("motif apply --proposal", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(NextStep.AskPerson, RefusalCatalog.Specs[RefusalCodes.ApplyPersonApprovalsNeedPerson].Next!.Command);
    }

    [Fact]
    public void AnMcpCallerIsRefusedAProposalHoldingAPersonsApproval()
    {
        var proposalId = ProposalWithPersonApproval();

        var result = Apply(proposalId, TestActors.Mcp);

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAutonomousCliCallerIsRefusedBeforeTheGateIsRead()
    {
        var proposalId = ProposalWithPersonApproval();

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply the approvals"), NoTrial: true));

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void TheActorOnTheRequestAloneMakesAnApplyAnAgents()
    {
        var proposalId = ProposalWithPersonApproval();

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply the approvals"), NoTrial: true));

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentActorOnTheRequestIsHeldToTheMessageRule()
    {
        var proposalId = ProposalWithPersonApproval();

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent, NoTrial: true));

        Assert.Equal(RefusalCodes.ApplyMessageRequired, result.Refusal!.Code);
    }

    [Theory]
    [InlineData("flag")]
    [InlineData("env")]
    public void TheAutonomousCliRefusesAndTellsTheAgentToAskThePerson(string mode)
    {
        var proposalId = ProposalWithPersonApproval();
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "cli-worker-" + mode);
        var start = CliProcess.CreateStartInfo(root, null, false);
        if (mode == "env") start.Environment["MOTIF_AUTONOMOUS"] = "1";
        var args = new List<string> { "apply", "--proposal", proposalId, "--project", _fwDataPath, "--no-trial", "--message", "Apply approvals", "--json" };
        if (mode == "flag") args.Add("--autonomous");

        var run = CliInProcess.Run(start, [.. args]);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(RefusalCodes.ApplyPersonApprovalsNeedPerson, run.Output + run.Error, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnMcpCallerIsPastTheApprovalCheckButHeldToTheGreenTrialGate()
    {
        var proposalId = ProposalWithoutApproval();

        var result = Apply(proposalId, TestActors.Mcp);

        Assert.Equal(RefusalCodes.ApplyTrialGate, result.Refusal?.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAutonomousCallerIsNotRefusedForApprovalsOnAProposalWithNone()
    {
        var proposalId = ProposalWithoutApproval();

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply a lane's own gloss"), NoTrial: true));

        // The check passes; the refusal comes from the missing green Trial.
        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
        Assert.Equal(RefusalCodes.ApplyTrialGate, result.Refusal?.Code);
    }

    [Fact]
    public void APersonAppliesAProposalHoldingTheirOwnApproval()
    {
        var proposalId = ProposalWithPersonApproval();
        // This fixture's Trial has no gate verdict, which would hold a person too.
        File.Delete(Path.ChangeExtension(_fwDataPath, ".motif.toml"));

        var result = Apply(proposalId, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void APersonAppliesAProposalWithNoApproval()
    {
        var proposalId = ProposalWithoutApproval();
        // This fixture's Trial has no gate verdict, which would hold a person too.
        File.Delete(Path.ChangeExtension(_fwDataPath, ".motif.toml"));

        var result = Apply(proposalId, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentIsRefusedBeforeAnyTrialIsRead()
    {
        // The Proposal has a Trial Dry Run but no recorded Trial report, so a read Trial would refuse first.
        var proposalId = ProposalWithPersonApproval();

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, new ApplyAttribution("Apply")));

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    // The pending changes are the Draft FieldWorks' save boundary applies; a person staged the disapproval into it.
    private void StagePendingChanges(bool withPersonApproval)
    {
        _ = RestoreBase();
        var draftName = ProjectStoreCommand.Run(_fwDataPath, ProductVersion, (database, _) =>
            CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person))).Value!;
        if (withPersonApproval)
        {
            var composed = ProposalCommands.ComposeEditAnalysisDecision(new(_fwDataPath, ProductVersion, draftName,
                JsonSerializer.Serialize(new { decision = "disapprove", analysis = CanonicalId.FromGuid(_text.ApprovedAnalysisId).Value })), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
            return;
        }
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, draftName,
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "pending gloss"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
    }

    [Fact]
    public void AnAgentIsRefusedPendingChangesHoldingAPersonsApprovalAndToldTheCommandThePersonRuns()
    {
        StagePendingChanges(withPersonApproval: true);

        var result = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Mcp, new ApplyAttribution("Apply")));

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal!.Code);
        Assert.Contains("motif apply --all-pending", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--proposal", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentIsNotRefusedPendingChangesWithNoPersonApproval()
    {
        StagePendingChanges(withPersonApproval: false);

        // No runner starts and the wait is one second: reaching the Dry Run proves the check passed.
        var result = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Agent,
            new ApplyAttribution("Apply the pending gloss"), NoBackground: true),
            dryRunTimeout: TimeSpan.FromSeconds(1), runnerLauncher: new IdleRunnerLauncher());

        Assert.False(result.Succeeded);
        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
        Assert.Equal(RefusalCodes.JobWaitTimeout, result.Refusal?.Code);
    }

    [Fact]
    public async Task APersonsApplyOfThePendingChangesAndTheirReviewSayNoGateWasJudged()
    {
        StagePendingChanges(withPersonApproval: false);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
            var pending = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person);
            var review = SIL.Motif.Commands.Review.ProposalReview.Read(database, project,
                new ProposalRepository(database).GetDraft(pending).ProposalId.Value, TestActors.Person,
                FakeParser.ExecutablePath);
            Assert.True(review.Succeeded, review.Refusal?.Message);
            Assert.Contains("No gate was judged", System.Text.Json.JsonSerializer.Serialize(review.Value!.Readiness),
                StringComparison.Ordinal);
        }
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(
            Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "all-pending-runner")));

        var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Person),
            dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);

        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.Contains("No gate was judged", applied.Value!.Summary, StringComparison.Ordinal);
    }

    private sealed class IdleRunnerLauncher : IJobRunnerLauncher
    {
        public JobRunnerLaunchOptions Options { get; } = new(MachineScope.TempRoot, null);

        public void Start(string projectPath, Action<string>? reportWarning = null) { }
    }

    [Fact]
    public void TheLibraryRouteRefusesAnAgentAProposalHoldingAPersonsApproval()
    {
        var proposalId = ProposalWithPersonApproval();

        var result = BuildProjection(proposalId, TestActors.Mcp);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void TheLibraryRouteDoesNotRefuseAnAgentAProposalWithNoPersonApproval()
    {
        var proposalId = ProposalWithoutApproval();

        var result = BuildProjection(proposalId, TestActors.Mcp);

        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
    }

    [Fact]
    public void TheLibraryRouteLetsAPersonApplyTheirOwnApproval()
    {
        var proposalId = ProposalWithPersonApproval();

        var result = BuildProjection(proposalId, TestActors.Person);

        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
    }

    private CommandOutcome<ApplyProjection> BuildProjection(string proposalId, Actor actor) =>
        BuildProjectionCore(proposalId, actor);

    private CommandOutcome<ApplyProjection> BuildProjectionCore(string proposalId, Actor actor)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        return ProposalCommands.BuildApplyProjection(database, project, proposalId, actor, lease: null, attribution: new ApplyAttribution("Apply"));
    }

    // The operations alone decide these, so only the rules that read no project can answer.
    private Refusal? Admit(IReadOnlyList<OperationEnvelope> operations, Actor actor)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        return ApplyAdmission.Check(new ApplyAdmissionContext(database, project, CanonicalId.Parse(ProposalId),
            () => operations, actor), ApplyAdmissionPhase.Readiness);
    }

    [Theory]
    [InlineData(WfiAnalysisOperationKinds.AddRefEvaluations, true)]
    [InlineData(WfiAnalysisOperationKinds.RemoveRefEvaluations, true)]
    [InlineData(ScriptureApprovalOperationKinds.Approve, true)]
    [InlineData(ScriptureApprovalOperationKinds.Clear, true)]
    [InlineData(WfiWordformSpellingStatusOperationKinds.SetSpellingStatus, true)]
    [InlineData(WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus, true)]
    [InlineData("lexicon/entry/setGloss", false)]
    public void OnlyTheApprovalKindsAreRefusedToAnAgentAndNeverToAPerson(string kind, bool refused)
    {
        _ = RestoreBase();
        var operation = new OperationEnvelope(CanonicalId.Mint(), kind, target: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { }));

        Assert.Equal(refused ? RefusalCodes.ApplyPersonApprovalsNeedPerson : null,
            Admit([operation], TestActors.Mcp)?.Code);
        Assert.Equal(refused, Admit([operation], TestActors.Agent) is not null);
        Assert.Null(Admit([operation], TestActors.Person));
    }

    // A person staged the spelling status; an agent's Apply of it is refused.
    [Theory]
    [InlineData(WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)]
    [InlineData(WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus)]
    public void AnAgentApplyOfAPersonsSpellingStatusIsRefusedLikeAnApproval(string kind)
    {
        _ = RestoreBase();
        var spelling = new OperationEnvelope(CanonicalId.Mint(), kind, target: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { value = 2 }));
        var approval = new OperationEnvelope(CanonicalId.Mint(), WfiAnalysisOperationKinds.AddRefEvaluations,
            target: CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { }));

        var refusal = Admit([spelling], TestActors.Mcp);
        var approvalRefusal = Admit([approval], TestActors.Mcp);

        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, refusal?.Code);
        Assert.Equal(approvalRefusal!.Code, refusal!.Code);
        Assert.Equal(approvalRefusal.Message.Replace(WfiAnalysisOperationKinds.AddRefEvaluations, kind), refusal.Message);
        Assert.Contains(kind, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("motif apply --proposal", refusal.Message, StringComparison.Ordinal);
    }

    // No agent stages a spelling status: AgentApprovalTests.AnAgentsSpellingStatusOperationIsRefusedByKind*.
}
