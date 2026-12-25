using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Parsimony;

public sealed partial class ConditionReviewRecipeAcceptanceTests
{
    [RealParserFact]
    public async Task DisapprovedReadingKeptDispositionUsesTheActualMeasureFinding()
    {
        var (fixture, projectPath) = shared.CopyUnconditionedFallback(pristine,
            Path.Combine(_root, "disapproved-reading-project"));

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "disapproved-reading-dispositions"), "R-word-disapproved-produced",
            "The Disapproved label concerns sense rather than this morphology, so both readings remain available.",
            fixture.Words);
    }

    [ParsimonyFactsFact]
    public async Task UnconditionedAllomorphKeptDispositionUsesTheActualMeasureFinding()
    {
        var (_, projectPath) = shared.CopyUnconditionedNoFallback(pristine,
            Path.Combine(_root, "unconditioned-allomorph-project"));

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "unconditioned-allomorph-dispositions"), "R-allo-unconditioned",
            "The unconditioned variant is the confirmed final fallback outside the conditioned contexts.");
    }

    [RealParserFact]
    public async Task BroadEnvironmentKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        string targetAllomorph;
        IReadOnlyList<string> words;
        using (var cache = pristine.NewScratch())
        {
            var fixture = MakeBroadEnvironmentDispositionFixture(cache);
            targetAllomorph = fixture.TargetAllomorph;
            words = fixture.Words;
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "broad-environment-dispositions"), "R-env-broad",
            "The held-out form confirms that the broader environment remains productive.", words,
            findingIdentity: targetAllomorph);
    }

    [ParsimonyFactsFact]
    public async Task NaturalClassKeptDispositionUsesTheActualMeasureFinding()
    {
        var (fixture, _, _, report) = await shared.EnsureBroadEnvironmentReportedAsync(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(shared.BroadProjectPath,
            shared.BroadWorkerRoot, "R-nc-excess",
            "The additional class members remain productive in held-out forms.",
            findingIdentity: fixture.WideClass, precomputedBeforeReport: report, skipInitialize: true);
    }

}
