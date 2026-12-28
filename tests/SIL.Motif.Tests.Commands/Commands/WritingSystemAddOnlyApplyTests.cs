using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Apply of a Draft that adds a vernacular writing system, end to end.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class WritingSystemAddOnlyApplyTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private static ComposeStepRequest AddLatin() => new("compose-add-vernacular-writing-system",
        JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "add", null);

    private static ComposeStepRequest SetDefault() => new("compose-set-default-vernacular",
        JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "default", null);

    // The store already holds the LDML file, so the in-process Dry Run does not add one under the Baseline digest.
    private string Project()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.ServiceLocator.WritingSystemManager.GetOrSet("ta-Latn", out _);
        cache.ServiceLocator.WritingSystemManager.Save();
        new FwDataProjectLoader().SavePrivate(cache);
        return path;
    }

    private static string FinalizedAndDryRun(string path, params ComposeStepRequest[] steps)
    {
        Assert.True(ProposalCommands.New(new(path, Version, "ws", "Writing system"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.Compose(new(path, Version, "ws", steps, null), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "ws", "Writing system", "Adds the phonemic writing system.");
        var finalized = DraftRationale.Finalize(new(path, Version, "ws"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        return finalized.Value.ProposalId;
    }

    [Fact]
    public void AnAddOnlyDraftAppliesWithoutForce()
    {
        var path = Project();
        var proposalId = FinalizedAndDryRun(path, AddLatin());

        var applied = ProposalCommands.Apply(new(path, Version, proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public void ADraftThatAlsoMakesItTheDefaultStillGetsApplyNotReady()
    {
        var path = Project();
        var proposalId = FinalizedAndDryRun(path, AddLatin(), SetDefault());

        var applied = ProposalCommands.Apply(new(path, Version, proposalId, TestActors.Person));

        Assert.False(applied.Succeeded);
        Assert.Equal("apply.not-ready", applied.Refusal!.Code);
    }

    [Fact]
    public void TheTrialGateExemptsAnAddOnlyDraftWhenAVernacularWritingSystemExists()
    {
        var path = Project();
        var add = new OperationEnvelope(CanonicalId.Mint(), LangProjectVernacularWritingSystemOperationKinds.AddVernacular,
            target: CanonicalId.FromGuid(Guid.NewGuid()), after: JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }));

        Assert.True(AutonomousTrialGate.ExemptOperations(new ProjectLocator(path, "p"), [add]));
    }

    [Fact]
    public void TheTrialGateExemptsAProposalThatOnlyRegistersOrEditsSources()
    {
        var project = new ProjectLocator("/none/p.fwdata", "p");
        OperationEnvelope Op(string kind) => new(CanonicalId.Mint(), kind, target: CanonicalId.FromGuid(Guid.NewGuid()),
            after: JsonSerializer.SerializeToElement(new { name = "x" }));

        Assert.True(AutonomousTrialGate.ExemptOperations(project, [Op(ScriptureSourceOperationKinds.Create)]));
        Assert.True(AutonomousTrialGate.ExemptOperations(project, [Op(ScriptureSourceOperationKinds.Create),
            Op(ScriptureSourceOperationKinds.SetName), Op(ScriptureSourceOperationKinds.SetContext),
            Op(ScriptureSourceOperationKinds.SetVersification), Op(ScriptureSourceOperationKinds.SetStatus),
            Op(ScriptureSourceOperationKinds.SetPath)]));
    }

    [Fact]
    public void ASourceOperationBesideAGrammarOperationStaysGated()
    {
        var project = new ProjectLocator(Project(), "p");
        var source = new OperationEnvelope(CanonicalId.Mint(), ScriptureSourceOperationKinds.Create,
            target: CanonicalId.FromGuid(Guid.NewGuid()), after: JsonSerializer.SerializeToElement(new { name = "x" }));
        var grammar = new OperationEnvelope(CanonicalId.Mint(), LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular,
            target: CanonicalId.FromGuid(Guid.NewGuid()), after: JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }));

        Assert.False(AutonomousTrialGate.ExemptOperations(project, [source, grammar]));
    }

    [Fact]
    public void ASourceOccurrenceApproveOrClearStaysGatedAndAnAgentIsRefusedIt()
    {
        var project = new ProjectLocator(Project(), "p");
        OperationEnvelope Op(string kind) => new(CanonicalId.Mint(), kind, target: CanonicalId.FromGuid(Guid.NewGuid()),
            after: JsonSerializer.SerializeToElement(new { name = "x" }));
        var approve = Op(ScriptureApprovalOperationKinds.Approve);

        Assert.False(AutonomousTrialGate.ExemptOperations(project, [approve]));
        Assert.False(AutonomousTrialGate.ExemptOperations(project, [Op(ScriptureSourceOperationKinds.Create), approve]));
        Assert.False(AutonomousTrialGate.ExemptOperations(project, [Op(ScriptureApprovalOperationKinds.Clear)]));
        Assert.NotNull(ProposalCommands.AgentApprovalRefusal([approve]));
        Assert.NotNull(ProposalCommands.AgentApprovalRefusal([Op(ScriptureSourceOperationKinds.Create), approve]));
        Assert.NotNull(ProposalCommands.AgentApprovalRefusal([Op(ScriptureApprovalOperationKinds.Clear)]));
    }
}
