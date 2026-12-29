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

    [Fact]
    public void AnAnalysisNamedAnywhereInAnotherOperationIsLeftOut()
    {
        var (retargets, places) = Retargeting(analyses: 12);
        var only = retargets.Where(operation => operation.Kind == AllomorphRetargetOperationKinds.SetBundleMorph).ToArray();
        var named = places.Values.Select(place => place.Analysis).Take(9).ToArray();
        JsonElement Holding(CanonicalId id) => JsonSerializer.SerializeToElement(new { nested = new[] { id.Value } });
        OperationEnvelope Other(CanonicalId? entity = null, CanonicalId? target = null, JsonElement? after = null,
            Placement? placement = null, CanonicalId? depends = null, CanonicalId? storage = null,
            string? rationale = null, JsonElement? extensions = null, JsonElement? provenance = null) =>
            new(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss, entity, target, after, placement,
                depends is { } edge ? [new OperationDependency(edge)] : null, storage, rationale, null,
                provenance is { } item ? [item] : null, extensions);
        OperationEnvelope[] others =
        [
            Other(entity: named[0]), Other(target: named[1]), Other(after: Holding(named[2])),
            Other(placement: new Placement(named[3], null)), Other(depends: named[4]), Other(storage: named[5]),
            Other(rationale: "see " + named[6].Value), Other(extensions: Holding(named[7])),
            Other(provenance: Holding(named[8])),
        ];

        var declared = ProposalRetargets.From([.. only, .. others], places.GetValueOrDefault);

        Assert.Equal(places.Values.Select(place => place.Analysis.Value).Except(named.Select(id => id.Value))
            .Order(StringComparer.Ordinal), declared.ByAnalysis.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnAnalysisNamedInAnotherSpellingOfItsIdIsLeftOut()
    {
        var (retargets, places) = Retargeting(analyses: 1);
        var only = retargets.Where(operation => operation.Kind == AllomorphRetargetOperationKinds.SetBundleMorph);
        var analysis = places.Values.Single().Analysis;
        // The last character's low four bits are unused, so this is the same GUID written another way.
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var other = CanonicalId.Parse(analysis.Value[..^1] + alphabet[alphabet.IndexOf(analysis.Value[^1]) + 1]);
        Assert.Equal(analysis, other);
        Assert.NotEqual(analysis.Value, other.Value);

        var declared = ProposalRetargets.From(
            [.. only, new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss, target: other)],
            places.GetValueOrDefault);

        Assert.Empty(declared.ByAnalysis);
    }

    [Fact]
    public void PlacingRetargetsDoesNotSerializeEveryOtherOperation()
    {
        var (operations, places) = Retargeting(analyses: 2_000);
        var others = operations.Where(operation => operation.Kind != AllomorphRetargetOperationKinds.SetBundleMorph).ToArray();

        var placing = WorkBudget.Measure(() => ProposalRetargets.From(others, places.GetValueOrDefault)).AllocatedBytes;
        var serializing = WorkBudget.Measure(() => Text(others)).AllocatedBytes;

        Assert.True(placing * 2 < serializing,
            $"placing allocated {placing:N0} bytes, serializing the same operations {serializing:N0}.");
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
