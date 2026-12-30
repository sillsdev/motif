using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Through each real Apply entry point, an agent's Proposal holding an uncited operation is refused
/// <c>apply.agent-changes-uncited</c> and one citing a Guide section that is gone is refused <c>apply.guide-section-missing</c>
/// (issue 1347); one citing a section that exists is not refused for either.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GuideCiteRequiredApplyTests : ApplyPromotionGatingFixtureBase
{
    private static int _drafts;

    public GuideCiteRequiredApplyTests(PristineProjectFixture pristine) : base(pristine)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(_fwDataPath, cacheLease);
        SeededGdrs.Seed(cache);
        new FwDataProjectLoader().Save(cache);
        WriteGateConfiguration();
    }

    public enum Defect { None, Uncited, SectionDeleted }

    // Stages a cited gloss with a citation-form edit (so the Trial gate applies), then applies the defect.
    private void StageAsAgent(string draftName, Defect defect)
    {
        using (GuideCitation.Enter(["GDR-1"]))
        {
            var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, draftName,
                CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "agent gloss " + draftName), TestActors.Mcp);
            Assert.True(added.Succeeded, added.Refusal?.Message);
        }
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var repository = new ProposalRepository(database);
            var draft = ProposalCommands.DeserializeDraft(repository.GetDraft(draftName).ProposalJson!);
            draft.Operations.Add(new DraftOperation
            {
                OperationId = CanonicalId.Mint("operation/").Value,
                Kind = LexEntryCitationFormOperationKinds.SetCitationForm,
                Target = CanonicalId.FromGuid(_seed.FirstEntryId).Value,
                After = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["ws"] = JsonSerializer.SerializeToElement(NewLangProjFixture.VernacularTag),
                    ["text"] = JsonSerializer.SerializeToElement("agent citation " + draftName),
                },
                Provenance = draft.Operations[0].Provenance.ToList(),
            });
            repository.SaveDraft(draftName, ProposalCommands.SerializeDraft(draft));
        }
        if (defect == Defect.Uncited) ReplaceRefs(draftName, new OperationGuideRefs(OperationGuideRefs.Agent, []));
    }

    private void ReplaceRefs(string draftName, OperationGuideRefs refs)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new ProposalRepository(database);
        var draft = ProposalCommands.DeserializeDraft(repository.GetDraft(draftName).ProposalJson!);
        foreach (var operation in draft.Operations)
            operation.Provenance = OperationGuideRefs.Replace(operation.Provenance, refs).ToList();
        repository.SaveDraft(draftName, ProposalCommands.SerializeDraft(draft));
    }

    private void DeleteSection(string id)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease);
        var section = GdrSectionLookup.FindSection(cache, id)!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.DomainDataByFlid.DeleteObj(section.Hvo));
        loader.Save(cache);
        using var verify = loader.LoadCache(_fwDataPath);
        Assert.Null(GdrSectionLookup.FindSection(verify, id));
    }

    private string FinalizedProposal(Defect defect)
    {
        var draft = "cite-apply-" + Interlocked.Increment(ref _drafts);
        var proposalId = FinalizeAndTrial(draft, name => StageAsAgent(name, defect));
        if (defect == Defect.SectionDeleted) DeleteSection("GDR-1");
        if (defect == Defect.None) RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        return proposalId;
    }

    private static void AssertRefused(string code, CommandOutcome<ApplyPendingResult> result) =>
        Assert.Equal(code, result.Refusal?.Code);

    private static string? CodeFor(Defect defect) => defect switch
    {
        Defect.Uncited => RefusalCodes.ApplyAgentChangesUncited,
        Defect.SectionDeleted => RefusalCodes.ApplyGuideSectionMissing,
        _ => null,
    };

    [Theory]
    [InlineData(Defect.Uncited)]
    [InlineData(Defect.SectionDeleted)]
    public void TheCliApplyOfAProposalIsRefusedWhatItHolds(Defect defect)
    {
        var proposalId = FinalizedProposal(defect);

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, Attribution: new ApplyAttribution("Apply"), NoTrial: true));

        AssertRefused(CodeFor(defect)!, result);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData(Defect.Uncited)]
    [InlineData(Defect.SectionDeleted)]
    public void TheWorkerApplyOfAProposalIsRefusedWhatItHolds(Defect defect)
    {
        var proposalId = FinalizedProposal(defect);

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Mcp, Attribution: new ApplyAttribution("Apply")));

        Assert.Equal(CodeFor(defect), result.Refusal?.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData(Defect.Uncited)]
    [InlineData(Defect.SectionDeleted)]
    public void TheCliApplyOfThePendingChangesIsRefusedWhatTheyHold(Defect defect)
    {
        var draftName = ProjectStoreCommand.Run(_fwDataPath, ProductVersion, (database, _) =>
            CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person))).Value!;
        StageAsAgent(draftName, defect);
        if (defect == Defect.SectionDeleted) DeleteSection("GDR-1");

        var result = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Mcp, Attribution: new ApplyAttribution("Apply"), NoBackground: true));

        AssertRefused(CodeFor(defect)!, result);
    }

    [Fact]
    public void AnUncitedOperationDoesNotStopAPersonsApply()
    {
        var proposalId = FinalizedProposal(Defect.Uncited);

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person, Attribution: new ApplyAttribution("Apply")));

        Assert.NotEqual(RefusalCodes.ApplyAgentChangesUncited, result.Refusal?.Code);
    }

    [Fact]
    public void ACitedSectionThatExistsIsRefusedByNeitherEntryPoint()
    {
        var proposalId = FinalizedProposal(Defect.None);

        var cli = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, Attribution: new ApplyAttribution("Apply"), NoTrial: true));
        var worker = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Mcp, Attribution: new ApplyAttribution("Apply")));

        Assert.Equal(RefusalCodes.ApplyTrialGate, cli.Refusal?.Code);
        Assert.NotEqual(RefusalCodes.ApplyGuideSectionMissing, cli.Refusal?.Code);
        Assert.NotEqual(RefusalCodes.ApplyGuideSectionMissing, worker.Refusal?.Code);
        Assert.NotEqual(RefusalCodes.ApplyAgentChangesUncited, worker.Refusal?.Code);
    }
}
