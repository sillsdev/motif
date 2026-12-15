using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Pins which refusal each Apply door gives first when a Proposal trips more than one admission rule.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyAdmissionOrderTests : ApplyPromotionGatingFixtureBase
{
    private const string McpCaller = CallerIdentity.McpPrefix + "lane/agent/session";
    private readonly SeededText _text;

    public ApplyAdmissionOrderTests(PristineProjectFixture pristine) : base(pristine)
    {
        using var cache = new FwDataProjectLoader().LoadCache(_fwDataPath);
        _text = SeededProject.SeedText(cache, _seed);
        new FwDataProjectLoader().Save(cache);
        WriteGateConfiguration();
    }

    // A Proposal holding a person's approval, and a different Draft of pending changes standing beside it.
    private string ProposalWithApprovalBesidePendingChanges(string draftName)
    {
        var proposalId = FinalizeAndTrial(draftName, draft => Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(
            _fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "disapprove", analysis = CanonicalId.FromGuid(_text.ApprovedAnalysisId).Value,
            }))).Succeeded));
        var pending = ProjectStoreCommand.Run(_fwDataPath, ProductVersion, (database, _) =>
            CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database)))).Value!;
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, pending,
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "pending gloss")).Succeeded);
        return proposalId;
    }

    [Fact]
    public void PendingChangesAreRefusedBeforeAPersonsApprovalAtTheApplyCore()
    {
        var proposalId = ProposalWithApprovalBesidePendingChanges("order-core");

        using var mcp = CallerIdentity.Enter(McpCaller);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var result = ProposalCommands.BuildApplyProjection(database, project, proposalId);

        Assert.Equal(RefusalCodes.ApplyPendingChanges, result.Refusal?.Code);
    }

    [Fact]
    public void PendingChangesAreRefusedBeforeAPersonsApprovalAtApplyAllPending()
    {
        var proposalId = ProposalWithApprovalBesidePendingChanges("order-workflow");

        using var mcp = CallerIdentity.Enter(McpCaller);
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, NoTrial: true));

        Assert.Equal(RefusalCodes.ApplyPendingChanges, result.Refusal?.Code);
    }
}
