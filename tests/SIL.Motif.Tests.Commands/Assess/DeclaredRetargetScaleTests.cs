using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Assess;

public sealed class DeclaredRetargetScaleTests
{
    [Fact]
    public void ManyRetargetedAnalysesReadEachOtherOperationsTextOnce()
    {
        var (operations, places) = Retargeting(analyses: 200);
        var reads = new ReadCounter();
        var others = operations.Count(operation => operation.Kind != AllomorphRetargetOperationKinds.SetBundleMorph);

        ProposalRetargets.From(operations, places.GetValueOrDefault,
            rest => new CountedList<string>(Text(rest), reads));

        WorkBudget.AssertReads(reads, others, 1, "placing the retargets");
    }

    [Fact]
    public void TheAnalysesLeftOutAreTheOnesTheOldScanLeftOut()
    {
        var (operations, places) = Retargeting(analyses: 200);

        var declared = ProposalRetargets.From(operations, places.GetValueOrDefault);

        var others = Text(operations.Where(operation => operation.Kind != AllomorphRetargetOperationKinds.SetBundleMorph));
        var scanned = places.Values
            .Where(place => !others.Any(text => place.Bundles.Append(place.Analysis)
                .Any(id => text.Contains(id.Value, StringComparison.Ordinal))))
            .Select(place => place.Analysis.Value)
            .Order(StringComparer.Ordinal).ToArray();
        Assert.InRange(scanned.Length, 1, places.Count - 1);
        Assert.Equal(scanned, declared.ByAnalysis.Keys.Order(StringComparer.Ordinal));
    }

    private static IReadOnlyList<string> Text(IEnumerable<OperationEnvelope> operations) =>
        operations.Select(operation => JsonSerializer.Serialize(operation, MotifJson.CreateOptions())).ToArray();

    // Every third analysis is also named elsewhere: as a target, through a bundle, or inside a text.
    private static (IReadOnlyList<OperationEnvelope>, Dictionary<CanonicalId, ProposalRetargets.BundlePlace>) Retargeting(
        int analyses)
    {
        var operations = new List<OperationEnvelope>();
        var places = new Dictionary<CanonicalId, ProposalRetargets.BundlePlace>();
        for (var index = 0; index < analyses; index++)
        {
            var analysis = CanonicalId.Mint();
            var stem = CanonicalId.Mint();
            var suffix = CanonicalId.Mint();
            places.Add(suffix, new ProposalRetargets.BundlePlace(analysis, 1, [stem, suffix]));
            operations.Add(new OperationEnvelope(CanonicalId.Mint(), AllomorphRetargetOperationKinds.SetBundleMorph,
                target: suffix, after: JsonSerializer.SerializeToElement(new
                {
                    retiredForm = CanonicalId.Mint().Value,
                    replacement = CanonicalId.Mint().Value,
                })));
            var (target, text) = (index % 9) switch
            {
                0 => (analysis, "plain"),
                3 => (stem, "plain"),
                6 => (CanonicalId.Mint(), "mentions " + analysis.Value + " in passing"),
                _ => (CanonicalId.Mint(), "plain"),
            };
            operations.Add(new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss, target: target,
                after: JsonSerializer.SerializeToElement(new { ws = "en", text })));
        }
        return (operations, places);
    }
}
