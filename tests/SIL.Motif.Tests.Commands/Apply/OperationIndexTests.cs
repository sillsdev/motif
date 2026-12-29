using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Apply;

public sealed class OperationIndexTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    [Fact]
    public void TheIndexedFootprintIsByteForByteTheScannedOne()
    {
        var source = new CreatingProposal(pristine);
        using var cache = pristine.NewScratch();
        foreach (var seed in new[] { 1, 2, 3 })
        {
            // A footprint only reads, so any order of the operations is a Proposal to compare on.
            var operations = source.Operations(120).ToArray();
            new Random(seed).Shuffle(operations);
            var proposal = CreatingProposal.Of(operations);

            var scanned = Read(new ScanLookup(operations));
            var indexed = Read(new OperationIndex(operations));

            Assert.NotEmpty(scanned);
            Assert.Equal(JsonSerializer.Serialize(scanned), JsonSerializer.Serialize(indexed));
            Assert.Equal(FootprintDigest.Compute(scanned), FootprintDigest.Compute(indexed));

            List<ExpectedEffect> Read(IOperationLookup lookup) =>
            [
                .. AffixAuthoringPrerequisites.Read(cache, proposal, lookup),
                .. AffixProcessPrerequisiteFootprint.Read(cache, proposal, lookup),
            ];
        }
    }

    [Fact]
    public void TheFirstCreateWinsAndTargetsKeepProposalOrder()
    {
        var target = CanonicalId.Mint();
        var entity = CanonicalId.Mint();
        OperationEnvelope Operation(CanonicalId? created) => new(CanonicalId.Mint(),
            LexEntrySensesOperationKinds.Create, created, target);
        var operations = new[] { Operation(entity), Operation(null), Operation(entity) };

        var index = new OperationIndex(operations);

        Assert.Same(operations[0], index.Creating(entity.ToGuid()));
        Assert.Equal(operations, index.Targeting(target.ToGuid()));
        Assert.Null(index.Creating(target.ToGuid()));
        Assert.Empty(index.Targeting(entity.ToGuid()));
    }

    // The lookup as it was: a scan of the whole Proposal per question.
    private sealed class ScanLookup(IReadOnlyList<OperationEnvelope> operations) : IOperationLookup
    {
        public OperationEnvelope? Creating(Guid id) =>
            operations.FirstOrDefault(operation => operation.EntityId?.ToGuid() == id);

        public IReadOnlyList<OperationEnvelope> Targeting(Guid id) =>
            operations.Where(operation => operation.Target?.ToGuid() == id).ToArray();
    }
}
