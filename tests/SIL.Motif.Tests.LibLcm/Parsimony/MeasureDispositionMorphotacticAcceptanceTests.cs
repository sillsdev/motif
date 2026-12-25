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
        var restored = shared.RestoreAdhocDuplicate(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(restored.ProjectPath,
            restored.WorkerRoot, "P-adhoc-duplicate",
            "Both prohibitions retain distinct linguistic explanations that are not yet captured in grouped facts.",
            skipInitialize: true);
    }

    [RealParserFact]
    public async Task ReviewedNegativeKeptDispositionUsesTheActualMeasureFinding()
    {
        var restored = shared.RestoreReviewedNegativeOrder(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(restored.ProjectPath,
            restored.WorkerRoot, "R-word-negative-accepted",
            "The reversed order is valid in a distinct use; revise the negative judgment separately and leave the grammar unchanged.",
            restored.Fixture.Words, skipInitialize: true);
    }

    [ParsimonyFactsFact]
    public async Task TemplatePrecedenceKeptDispositionUsesTheActualMeasureFinding()
    {
        var restored = shared.RestoreTemplatePrecedenceAlternative(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(restored.ProjectPath,
            restored.WorkerRoot, "R-tmpl-precedence",
            "Both slot orders are Approved; keep the current order while the alternative template scope is unresolved.",
            skipInitialize: true);
    }

    [ParsimonyFactsFact]
    public async Task SlotBlockingKeptDispositionUsesTheActualMeasureFinding()
    {
        var restored = shared.RestoreRequiredSlot(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(restored.ProjectPath,
            restored.WorkerRoot, "R-slot-blocking",
            "The required slot carries a meaningful marker, so its obligation remains in place.",
            findingIdentity: restored.Fixture.RequiredSlot, skipInitialize: true);
    }

    [ParsimonyFactsFact]
    public async Task UnslottedAffixKeptDispositionUsesTheActualMeasureFinding()
    {
        var restored = shared.RestoreAffixPosition(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(restored.ProjectPath,
            restored.WorkerRoot, "B-affix-unslotted",
            "The affix intentionally remains outside this template while its position is only partially ordered.",
            skipInitialize: true);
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
