using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// An agent's Apply (MCP, <c>--autonomous</c> or <c>MOTIF_AUTONOMOUS</c>) is refused a Proposal that holds approvals a person
/// staged and has not applied (issue 1223, item 1); a Proposal without them, and a person's Apply, are untouched.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class AgentApplyPersonApprovalsTests : ApplyPromotionGatingFixtureBase
{
    private const string McpCaller = CallerIdentity.McpPrefix + "lane/agent/session";
    private static readonly string ProposalId = CanonicalId.Mint("proposal/").Value;

    public AgentApplyPersonApprovalsTests(PristineProjectFixture pristine) : base(pristine)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(_fwDataPath, cacheLease);
        _text = SeededProject.SeedText(cache, _seed);
        new FwDataProjectLoader().Save(cache);
        WriteGateConfiguration();
    }

    private readonly SeededText _text;

    // A person stages the disapproval of an approved analysis, a change to the default user's evaluation.
    private string ProposalWithPersonApproval(string draftName)
    {
        var proposalId = FinalizeAndTrial(draftName, draft => Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(
            _fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "disapprove", analysis = CanonicalId.FromGuid(_text.ApprovedAnalysisId).Value,
            })), TestActors.Person).Succeeded));
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        return proposalId;
    }

    private string ProposalWithoutApproval(string draftName)
    {
        var proposalId = FinalizeAndTrial(draftName, "agent applies this gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        return proposalId;
    }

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
        var proposalId = ProposalWithPersonApproval("person-approval-mcp");

        using var mcp = TestActors.Enter(McpCaller);
        var result = Apply(proposalId, TestActors.Mcp);

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAutonomousCliCallerIsRefusedBeforeTheGateIsRead()
    {
        var proposalId = ProposalWithPersonApproval("person-approval-autonomous");

        using var autonomous = TestActors.EnterAutonomousCli();
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply the approvals"), NoTrial: true));

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void TheActorOnTheRequestAloneMakesAnApplyAnAgents()
    {
        var proposalId = ProposalWithPersonApproval("person-approval-actor-only");

        Assert.Throws<InvalidOperationException>(() => _ = CallerIdentity.Current);
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply the approvals"), NoTrial: true));

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentActorOnTheRequestIsHeldToTheMessageRuleWhateverTheAmbientCaller()
    {
        var proposalId = ProposalWithPersonApproval("person-approval-actor-message");

        using var person = TestActors.Enter("cli:person");
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent, NoTrial: true));

        Assert.Equal(RefusalCodes.ApplyMessageRequired, result.Refusal!.Code);
    }

    [Theory]
    [InlineData("flag")]
    [InlineData("env")]
    public void TheAutonomousCliRefusesAndTellsTheAgentToAskThePerson(string mode)
    {
        var proposalId = ProposalWithPersonApproval("person-approval-cli-" + mode);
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
        var proposalId = ProposalWithoutApproval("no-approval-mcp");

        using var mcp = TestActors.Enter(McpCaller);
        var result = Apply(proposalId, TestActors.Mcp);

        Assert.Equal(RefusalCodes.ApplyTrialGate, result.Refusal?.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAutonomousCallerIsNotRefusedForApprovalsOnAProposalWithNone()
    {
        var proposalId = ProposalWithoutApproval("no-approval-autonomous");

        using var autonomous = TestActors.EnterAutonomousCli();
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Apply a lane's own gloss"), NoTrial: true));

        // The check passes; the refusal comes from the missing green Trial.
        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
        Assert.Equal(RefusalCodes.ApplyTrialGate, result.Refusal?.Code);
    }

    [Fact]
    public void APersonAppliesAProposalHoldingTheirOwnApproval()
    {
        var proposalId = ProposalWithPersonApproval("person-approval-person");

        var result = Apply(proposalId, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void APersonAppliesAProposalWithNoApproval()
    {
        var proposalId = ProposalWithoutApproval("no-approval-person");

        var result = Apply(proposalId, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentIsRefusedBeforeAnyTrialIsRead()
    {
        // The Proposal has a Trial Dry Run but no recorded Trial report, so a read Trial would refuse first.
        var proposalId = ProposalWithPersonApproval("person-approval-trial-first");

        using var mcp = TestActors.Enter(McpCaller);
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, new ApplyAttribution("Apply")));

        AssertRefusedForThePerson(result, proposalId);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    // The pending changes are the Draft FieldWorks' save boundary applies; a person staged the disapproval into it.
    private void StagePendingChanges(bool withPersonApproval)
    {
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

        using var mcp = TestActors.Enter(McpCaller);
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

        using var mcp = TestActors.Enter(McpCaller);
        // No runner starts and the wait is one second: reaching the Dry Run proves the check passed.
        var result = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Agent,
            new ApplyAttribution("Apply the pending gloss"), NoBackground: true),
            dryRunTimeout: TimeSpan.FromSeconds(1), runnerLauncher: new IdleRunnerLauncher());

        Assert.False(result.Succeeded);
        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
        Assert.Equal(RefusalCodes.JobWaitTimeout, result.Refusal?.Code);
    }

    private sealed class IdleRunnerLauncher : IJobRunnerLauncher
    {
        public JobRunnerLaunchOptions Options { get; } = new(MachineScope.TempRoot, null);

        public void Start(string projectPath, Action<string>? reportWarning = null) { }
    }

    [Fact]
    public void TheLibraryRouteRefusesAnAgentAProposalHoldingAPersonsApproval()
    {
        var proposalId = ProposalWithPersonApproval("person-approval-library");

        using var mcp = TestActors.Enter(McpCaller);
        var result = BuildProjection(proposalId, TestActors.Mcp);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void TheLibraryRouteDoesNotRefuseAnAgentAProposalWithNoPersonApproval()
    {
        var proposalId = ProposalWithoutApproval("no-approval-library");

        using var mcp = TestActors.Enter(McpCaller);
        var result = BuildProjection(proposalId, TestActors.Mcp);

        Assert.NotEqual(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal?.Code);
    }

    [Fact]
    public void TheLibraryRouteLetsAPersonApplyTheirOwnApproval()
    {
        var proposalId = ProposalWithPersonApproval("person-approval-library-person");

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
        var operation = new OperationEnvelope(CanonicalId.Mint(), kind, target: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { }));

        using (TestActors.Enter(McpCaller))
            Assert.Equal(refused ? RefusalCodes.ApplyPersonApprovalsNeedPerson : null,
                Admit([operation], TestActors.Mcp)?.Code);
        using (TestActors.EnterAutonomousCli())
            Assert.Equal(refused, Admit([operation], TestActors.Agent) is not null);
        Assert.Null(Admit([operation], TestActors.Person));
    }

    // A person staged the spelling status; an agent's Apply of it is refused.
    [Theory]
    [InlineData(WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)]
    [InlineData(WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus)]
    public void AnAgentApplyOfAPersonsSpellingStatusIsRefusedLikeAnApproval(string kind)
    {
        var spelling = new OperationEnvelope(CanonicalId.Mint(), kind, target: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { value = 2 }));
        var approval = new OperationEnvelope(CanonicalId.Mint(), WfiAnalysisOperationKinds.AddRefEvaluations,
            target: CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { }));

        using var mcp = TestActors.Enter(McpCaller);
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
