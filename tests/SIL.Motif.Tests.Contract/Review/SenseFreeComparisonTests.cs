using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class SenseFreeComparisonTests
{
    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingFeatureValue Feature(int value, ReadingFeatureRole role = ReadingFeatureRole.Inflection, int path = 500) =>
        new(role, [Id(path)], [Id(value)]);

    private static ReadingMorpheme Morpheme() => new(Id(1), Id(2), [], ReadingSenseStatus.Resolved, Id(3), Id(4), Id(5), true,
        new ReadingDerivation(Id(6), Id(7)), [Feature(100)]);

    // One morpheme that differs from the first in one field each, and two readings of other lengths.
    private static IEnumerable<ReadingSignature> Variants()
    {
        var first = Morpheme();
        ReadingMorpheme[] changed =
        [
            first, first with { EntryId = Id(9) }, first with { MsaId = null }, first with { AllomorphId = Id(9) },
            first with { InflectionTypeId = null }, first with { IsStem = false }, first with { Derivation = null },
            first with { Derivation = new ReadingDerivation(Id(6), Id(9)) },
            first with { SenseId = Id(9) },
            first with { SenseId = null, SenseStatus = ReadingSenseStatus.Ambiguous, SenseCandidates = [Id(2), Id(9)] },
            first with { SenseId = null, SenseStatus = ReadingSenseStatus.Unresolved },
            first with { FeatureValues = [] }, first with { FeatureValues = [Feature(101)] },
            first with { FeatureValues = [Feature(100, ReadingFeatureRole.Stem)] },
            first with { FeatureValues = [Feature(100, path: 501)] },
            first with { FeatureValues = [Feature(100), Feature(101, path: 501)] },
        ];
        foreach (var morpheme in changed) yield return new ReadingSignature([morpheme]);
        yield return new ReadingSignature([first, first]);
        yield return new ReadingSignature([]);
    }

    [Fact]
    public void ComparingWithoutBuildingAgreesWithComparingTheBuiltReadings()
    {
        var readings = Variants().ToArray();
        foreach (var left in readings)
        foreach (var right in readings)
        {
            Assert.Equal(left.SenseFree().Id == right.SenseFree().Id, left.SameSenseFree(right));
            Assert.Equal(Bare(left).SenseFree().Id == Bare(right).SenseFree().Id, left.SameSenseAndFeatureFree(right));
        }

        static ReadingSignature Bare(ReadingSignature reading) =>
            new([.. reading.Morphemes.Select(morpheme => morpheme with { FeatureValues = [] })]);
    }
}
