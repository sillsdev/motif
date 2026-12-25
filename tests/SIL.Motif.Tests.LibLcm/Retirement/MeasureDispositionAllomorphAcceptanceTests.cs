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
        var (_, _, report) = await shared.EnsureOwnerReportedAsync(pristine);

        await ParsimonyMeasureDispositionAcceptance.AssertKeepRouteAsync(shared.OwnerProjectPath,
            shared.OwnerWorkerRoot, "P-allo-alternation-family",
            "The listed alternants are lexical patterns; a shared sound rule is not confirmed.",
            precomputedBeforeReport: report, skipInitialize: true);
    }
}
