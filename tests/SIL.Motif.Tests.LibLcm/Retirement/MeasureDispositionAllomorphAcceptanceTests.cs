using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.Parsimony;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Retirement;

public sealed partial class AllomorphRuleRetirementAcceptanceTests
{
    [ParsimonyFactsFact]
    public async Task AlternationFamilyKeptDispositionUsesTheActualMeasureFinding()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            _ = BuildOwnerFixture(cache, pristine.Seed);
            projectPath = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(projectPath,
            Path.Combine(_root, "alternation-family-dispositions"), "P-allo-alternation-family",
            "The listed alternants are lexical patterns; a shared sound rule is not confirmed.");
    }
}
