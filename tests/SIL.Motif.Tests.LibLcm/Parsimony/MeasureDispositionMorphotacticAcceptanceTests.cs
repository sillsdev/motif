using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Parsimony;

public sealed partial class MorphotacticRecipeAcceptanceTests
{
    /// <summary>Deletes the private scratch files created by this acceptance test instance.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [ParsimonyFactsFact]
    public async Task DuplicateProhibitionKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            var fixture = MakeAdhocSlotOrder(cache);
            var original = Resolve<IMoMorphAdhocProhib>(cache, fixture.FirstProhibition);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var duplicate = cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(duplicate);
                duplicate.FirstMorphemeRA = original.FirstMorphemeRA;
                duplicate.Adjacency = original.Adjacency;
                foreach (var target in original.RestOfMorphsRS) duplicate.RestOfMorphsRS.Add(target);
            });
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "adhoc-duplicate-dispositions"), "P-adhoc-duplicate",
            "Both prohibitions retain distinct linguistic explanations that are not yet captured in grouped facts.");
    }

    [RealParserFact]
    public async Task ReviewedNegativeKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        IReadOnlyList<string> words;
        using (var cache = pristine.NewScratch())
        {
            var fixture = MakeReviewedNegativeOrder(cache);
            var recordType = AddNotebookRecordType(cache, "Reviewed negative");
            ConfirmSurfaceNegative(cache, recordType, "katn");
            words = fixture.Words;
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "reviewed-negative-dispositions"), "R-word-negative-accepted",
            "The reversed order is valid in a distinct use; revise the negative judgment separately and leave the grammar unchanged.", words);
    }

    [ParsimonyFactsFact]
    public async Task TemplatePrecedenceKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            _ = MakeTemplatePrecedence(cache, includeAlternative: true);
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "template-precedence-dispositions"), "R-tmpl-precedence",
            "Both slot orders are Approved; keep the current order while the alternative template scope is unresolved.");
    }

    [ParsimonyFactsFact]
    public async Task SlotBlockingKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        string requiredSlot;
        using (var cache = pristine.NewScratch())
        {
            var fixture = MakeRequiredSlot(cache);
            requiredSlot = fixture.RequiredSlot;
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "slot-blocking-dispositions"), "R-slot-blocking",
            "The required slot carries a meaningful marker, so its obligation remains in place.",
            findingIdentity: requiredSlot);
    }

    [ParsimonyFactsFact]
    public async Task UnslottedAffixKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            _ = MakeAffixPosition(cache);
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "unslotted-affix-dispositions"), "B-affix-unslotted",
            "The affix intentionally remains outside this template while its position is only partially ordered.");
    }

    [ParsimonyFactsFact]
    public async Task AdhocSlotOrderKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            _ = MakeAdhocSlotOrder(cache, dispositionFindingFixture: true);
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "adhoc-slot-order-dispositions"), "B-adhoc-is-slot-order",
            "These rules express immediate adjacency, which a broader precedence rule would overstate.",
            findingIdPrefix: "B-adhoc-is-slot-order:adjacency:");
    }
}
