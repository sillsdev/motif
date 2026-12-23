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
        string projectPath;
        IReadOnlyList<string> words;
        using (var cache = pristine.NewScratch())
        {
            var fixture = MakeUnconditionedAllomorph(cache, broadFirst: true, includeSeparateFallback: true);
            projectPath = cache.ProjectId.Path;
            words = fixture.Words;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "disapproved-reading-dispositions"), "R-word-disapproved-produced",
            "The Disapproved label concerns sense rather than this morphology, so both readings remain available.", words);
    }

    [ParsimonyFactsFact]
    public async Task UnconditionedAllomorphKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            _ = MakeUnconditionedAllomorph(cache, broadFirst: true, includeSeparateFallback: false);
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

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
        string projectPath;
        string targetAllomorph;
        using (var cache = pristine.NewScratch())
        {
            var fixture = MakeBroadEnvironment(cache, includeWrongContextNegative: true);
            targetAllomorph = fixture.WideClass;
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "natural-class-dispositions"), "R-nc-excess",
            "The additional class members remain productive in held-out forms.",
            findingIdentity: targetAllomorph);
    }

}
