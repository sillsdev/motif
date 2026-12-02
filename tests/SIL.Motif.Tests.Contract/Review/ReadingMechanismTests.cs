using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class ReadingMechanismTests
{
    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    // A morpheme named by entry, MSA, allomorph and inflection type numbers.
    private static ReadingMorpheme Morph(int entry, int msa = 1, int allomorph = 1, int? inflection = null) =>
        new(Id(entry), Id(900001), [], ReadingSenseStatus.Resolved, Id(1000 + msa), Id(2000 + allomorph),
            inflection is { } type ? Id(3000 + type) : null, entry == 1, null, []);

    private static ReadingSignature Reading(params ReadingMorpheme[] morphemes) => new([.. morphemes]);

    public static TheoryData<string, ReadingSignature, ReadingSignature> Pairs => new()
    {
        { ReadingMechanisms.GhostCollapse, Reading(Morph(1), Morph(5), Morph(6)), Reading(Morph(1), Morph(6)) },
        { ReadingMechanisms.MsaRetarget, Reading(Morph(1), Morph(5, msa: 1)), Reading(Morph(1), Morph(5, msa: 2)) },
        { ReadingMechanisms.Reanalysis, Reading(Morph(1), Morph(5)), Reading(Morph(1), Morph(7)) },
        { ReadingMechanisms.Reanalysis, Reading(Morph(1), Morph(5)), Reading(Morph(2), Morph(6), Morph(7)) },
        { ReadingMechanisms.AllomorphChange, Reading(Morph(1), Morph(5, allomorph: 1)), Reading(Morph(1), Morph(5, allomorph: 2)) },
        { ReadingMechanisms.InflectionTypeChange, Reading(Morph(1), Morph(5, inflection: 1)), Reading(Morph(1), Morph(5, inflection: 2)) },
        { ReadingMechanisms.Unclassified, Reading(Morph(1)), Reading(Morph(1), Morph(5)) },
        { ReadingMechanisms.Unclassified, Reading(Morph(1)), Reading(Morph(1) with { IsStem = false }) },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void APairIsClassifiedFromWhichObjectsChanged(string expected, ReadingSignature retired, ReadingSignature added) =>
        Assert.Equal(expected, ReadingMechanisms.Classify(retired, added));

    [Fact]
    public void ARowTakesTheClassOfTheClosestReadingOnTheOtherSide()
    {
        var retired = Reading(Morph(1), Morph(5, msa: 1));
        ReadingSignature[] added = [Reading(Morph(1), Morph(7)), Reading(Morph(1), Morph(5, msa: 2))];

        Assert.Equal([ReadingMechanisms.MsaRetarget], ReadingMechanisms.ClassifyAgainst([retired], added, true));
        Assert.Equal([ReadingMechanisms.Reanalysis, ReadingMechanisms.MsaRetarget],
            ReadingMechanisms.ClassifyAgainst(added, [retired], false));
    }

    [Fact]
    public void ARowWithNothingOnTheOtherSideIsUnclassified() =>
        Assert.Equal([ReadingMechanisms.Unclassified], ReadingMechanisms.ClassifyAgainst([Reading(Morph(1))], [], true));

    [Fact]
    public void ARowWithAMechanismReadsBackAndAnUnknownOneIsRefused()
    {
        var signature = Reading(Morph(1));
        var row = ReadingManifestFormat.Row("w", signature, 2, null, ReadingMechanisms.MsaRetarget);

        Assert.EndsWith(", \"count\": 2, \"mechanism\": \"msa-retarget\"}", row);
        Assert.True(ReadingManifestFormat.TryParseRow(row, out _, out var key, out _));
        Assert.Equal(ReadingManifestFormat.Key(signature), key);
        Assert.False(ReadingManifestFormat.TryParseRow(row.Replace("msa-retarget", "invented", StringComparison.Ordinal), out _, out _, out _));
    }

    [Fact]
    public void ACloserReadingWinsEvenWhenAFartherOneIsClassified()
    {
        var retired = Reading(Morph(1));
        ReadingSignature closeButUnclassified = Reading(Morph(1) with { IsStem = false });
        ReadingSignature farButClassified = Reading(Morph(2));

        Assert.Equal([ReadingMechanisms.Unclassified],
            ReadingMechanisms.ClassifyAgainst([retired], [farButClassified, closeButUnclassified], true));
    }

    [Fact]
    public void AnEqualDistanceTieTakesTheFirstClassInTheFixedOrderWhateverTheCandidateOrder()
    {
        var retired = Reading(Morph(1), Morph(5, msa: 1, allomorph: 1));
        ReadingSignature byMsa = Reading(Morph(1), Morph(5, msa: 2, allomorph: 1));
        ReadingSignature byAllomorph = Reading(Morph(1), Morph(5, msa: 1, allomorph: 2));

        Assert.Equal([ReadingMechanisms.MsaRetarget], ReadingMechanisms.ClassifyAgainst([retired], [byMsa, byAllomorph], true));
        Assert.Equal([ReadingMechanisms.MsaRetarget], ReadingMechanisms.ClassifyAgainst([retired], [byAllomorph, byMsa], true));
    }

    [Fact]
    public void SeveralReadingsOnEachSideEachFindTheirOwnClosestReading()
    {
        var first = Reading(Morph(1), Morph(5, msa: 1), Morph(7));
        var second = Reading(Morph(1), Morph(6, allomorph: 1), Morph(8));
        ReadingSignature[] retired = [first, second];
        ReadingSignature[] added = [Reading(Morph(1), Morph(6, allomorph: 2), Morph(8)), Reading(Morph(1), Morph(5, msa: 2), Morph(7))];

        Assert.Equal([ReadingMechanisms.MsaRetarget, ReadingMechanisms.AllomorphChange], ReadingMechanisms.ClassifyAgainst(retired, added, true));
        Assert.Equal([ReadingMechanisms.AllomorphChange, ReadingMechanisms.MsaRetarget], ReadingMechanisms.ClassifyAgainst(added, retired, false));
    }

    [Fact]
    public void AGainOnlyWordAndALossOnlyWordAreUnclassified()
    {
        ReadingSignature[] readings = [Reading(Morph(1)), Reading(Morph(2))];

        Assert.Equal([ReadingMechanisms.Unclassified, ReadingMechanisms.Unclassified], ReadingMechanisms.ClassifyAgainst(readings, [], false));
        Assert.Equal([ReadingMechanisms.Unclassified, ReadingMechanisms.Unclassified], ReadingMechanisms.ClassifyAgainst(readings, [], true));
    }

    [Fact]
    public void ARowThatOnlyMovesTheMergedEntryMsaIsAnEntryMergeAndOneThatAlsoChangesAnotherMorphemeIsNot()
    {
        var merges = EntryMergeMap.From([(Id(5), Id(6))]);
        var retired = Reading(Morph(1), Morph(5, msa: 1));

        Assert.Equal(ReadingMechanisms.EntryMerge, ReadingMechanisms.Classify(retired, Reading(Morph(1), Morph(6, msa: 2)), merges));
        Assert.Equal(ReadingMechanisms.Reanalysis, ReadingMechanisms.Classify(retired, Reading(Morph(1), Morph(6, msa: 2)), null));
        Assert.Equal(ReadingMechanisms.Reanalysis, ReadingMechanisms.Classify(retired, Reading(Morph(1), Morph(7, msa: 2)), merges));
        Assert.Equal(ReadingMechanisms.InflectionTypeChange, ReadingMechanisms.Classify(
            Reading(Morph(1), Morph(8, inflection: 1), Morph(5)), Reading(Morph(1), Morph(8, inflection: 2), Morph(6)), merges));
        Assert.Contains(ReadingMechanisms.EntryMerge, ReadingMechanisms.All);
    }

    [Fact]
    public void ChainsOfMergesResolveTransitivelyAndACycleDoesNotHang()
    {
        var chain = EntryMergeMap.From([(Id(1), Id(2)), (Id(2), Id(3))]);
        Assert.Equal(Id(3), chain.Map(Id(1)));
        Assert.Equal(Id(3), chain.Map(Id(2)));
        Assert.Equal(Id(9), chain.Map(Id(9)));
        Assert.True(EntryMergeMap.From([(Id(1), Id(1))]).IsEmpty);
        Assert.NotNull(EntryMergeMap.From([(Id(1), Id(2)), (Id(2), Id(1))]).Map(Id(1)));
    }
}
