using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A project with a Text and a declared gate, and one Proposal that trips each Apply admission rule.</summary>
public abstract class ApplyAdmissionScenarios : ApplyPromotionGatingFixtureBase
{
    private protected readonly SeededText _text;

    protected ApplyAdmissionScenarios(PristineProjectFixture pristine) : base(pristine)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(_fwDataPath, cacheLease);
        _text = SeededProject.SeedText(cache, _seed);
        new FwDataProjectLoader().Save(cache);
        WriteGateConfiguration();
    }

    // A Proposal holding a person's approval, and a different Draft of pending changes standing beside it.
    protected string ProposalWithApprovalBesidePendingChanges(string draftName)
    {
        var proposalId = FinalizeAndTrial(draftName, draft => Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(
            _fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "disapprove", analysis = CanonicalId.FromGuid(_text.ApprovedAnalysisId).Value,
            })), TestActors.Person).Succeeded));
        var pending = ProjectStoreCommand.Run(_fwDataPath, ProductVersion, (database, _) =>
            CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person))).Value!;
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, pending,
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "pending gloss"), TestActors.Person).Succeeded);
        return proposalId;
    }

    // A Proposal an agent staged whose one operation carries the given Guide references.
    protected string AgentProposalCiting(IReadOnlyList<Guid> sections)
    {
        var id = CanonicalId.Mint("proposal/");
        var draft = new DraftDocument
        {
            ProposalId = id.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "lexical/lexSense/setGloss",
                    Target = CanonicalId.FromGuid(_seed.FirstSenseId).Value,
                    After = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["ws"] = JsonSerializer.SerializeToElement(NewLangProjFixture.AnalysisTag),
                        ["text"] = JsonSerializer.SerializeToElement("cited gloss"),
                    },
                    Provenance = [.. OperationGuideRefs.Replace([], new OperationGuideRefs(OperationGuideRefs.Agent, [.. sections]))],
                },
            ],
        };
        var json = ProposalCommands.BuildProposalJson(draft);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(id,
            IntentDigest.Compute(ProposalJsonParser.Parse(json)), json, "proposed", null, null, null), TestActors.Person.Identity);
        return id.Value;
    }

    protected string ProposalDeletingTheSeededText() => ProposalDeletingText(_text.TextId);

    protected string ProposalDeletingText(Guid textId)
    {
        var id = CanonicalId.Mint("proposal/");
        var draft = new DraftDocument
        {
            ProposalId = id.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["texts"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "texts/text/delete",
                    Target = CanonicalId.FromGuid(textId).Value,
                    After = new Dictionary<string, JsonElement>(StringComparer.Ordinal),
                },
            ],
        };
        var json = ProposalCommands.BuildProposalJson(draft);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(id,
            IntentDigest.Compute(ProposalJsonParser.Parse(json)), json, "proposed", null, null, null), TestActors.Person.Identity);
        return id.Value;
    }

    protected string ProposalDeletingTheSelectedText()
    {
        var proposalId = ProposalDeletingTheSeededText();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_fwDataPath, "evaluation", [_text.TextId], [],
            new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null)));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        return proposalId;
    }

    protected string ProposalFor(string rule, string name) => rule switch
    {
        "pending-changes" => ProposalWithApprovalBesidePendingChanges(name),
        "person-approvals" => FinalizeAndTrial(name, draft => Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(
            _fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "disapprove", analysis = CanonicalId.FromGuid(_text.ApprovedAnalysisId).Value,
            })), TestActors.Person).Succeeded)),
        "uncited" => AgentProposalCiting([]),
        "text-delete-person" => ProposalDeletingTheSeededText(),
        "text-selected" => ProposalDeletingTheSelectedText(),
        "missing-guide" => AgentProposalCiting([Guid.NewGuid()]),
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };
}
