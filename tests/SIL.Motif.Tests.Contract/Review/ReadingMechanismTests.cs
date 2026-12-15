using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using SIL.Motif.Tests.TestFixtures;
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
        var retired = Reading(Morph(1), Morph(5, msa: 11));
        ReadingSignature[] added = [Reading(Morph(1), Morph(7)), Reading(Morph(1), Morph(5, msa: 2))];

        Assert.Equal([ReadingMechanisms.MsaRetarget], ReadingMechanisms.ClassifyAgainst([retired], added, true));
        Assert.Equal([ReadingMechanisms.Reanalysis, ReadingMechanisms.MsaRetarget],
            ReadingMechanisms.ClassifyAgainst(added, [retired], false));
    }

    [Fact]
    public void AnAlertNamesASenseOnlyOrFeatureOnlySwapButTheManifestClassStaysUnclassified()
    {
        var plain = Reading(Morph(1), Morph(5));
        var otherSense = Reading(Morph(1), Morph(5) with { SenseId = Id(900002) });
        var feature = Reading(Morph(1), Morph(5) with { FeatureValues = [new(ReadingFeatureRole.Inflection, [Id(7001)], [Id(7002)])] });

        Assert.Equal(ReadingMechanisms.Unclassified, ReadingMechanisms.Classify(plain, feature));
        Assert.Equal(ReadingMechanisms.SenseChange, ReadingMechanisms.ForAlert(ReadingMechanisms.Unclassified, plain, [otherSense]));
        Assert.Equal(ReadingMechanisms.FeaturesChanged, ReadingMechanisms.ForAlert(ReadingMechanisms.Unclassified, plain, [feature]));
        Assert.Equal(ReadingMechanisms.Unclassified, ReadingMechanisms.ForAlert(ReadingMechanisms.Unclassified, plain, []));
        Assert.Equal(ReadingMechanisms.MsaRetarget, ReadingMechanisms.ForAlert(ReadingMechanisms.MsaRetarget, plain, [feature]));
        Assert.DoesNotContain(ReadingMechanisms.SenseChange, ReadingMechanisms.All);
        Assert.DoesNotContain(ReadingMechanisms.FeaturesChanged, ReadingMechanisms.All);
    }

    [Fact]
    public void ARowWithNothingOnTheOtherSideIsUnclassified() =>
        Assert.Equal([ReadingMechanisms.Unclassified], ReadingMechanisms.ClassifyAgainst([Reading(Morph(1))], [], true));

    [Fact]
    public void ARowWithAMechanismReadsBackAndAnUnknownOneIsRefused()
    {
        var signature = Reading(Morph(1));
        var row = ReadingManifestFormat.Row("w", signature, 2, null, ReadingMechanisms.MsaRetarget);

        Assert.Equal(["word", "signature", "count", "mechanism"], JsonAssert.Parse(row).AsObject().Select(member => member.Key));
        JsonAssert.HasMember(row, "count", 2);
        JsonAssert.HasMember(row, "mechanism", "msa-retarget");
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

    private static EntryMergeStep Step(int retired, int survivor, (int From, int To)[]? msas = null) =>
        new(Id(retired), Id(survivor),
            (msas ?? []).ToDictionary(pair => Id(1000 + pair.From), pair => Id(1000 + pair.To)), new Dictionary<string, string>(),
            new Dictionary<string, string>());

    // The survivor's morpheme once its MSA lists the retired entry's sense beside its own.
    private static ReadingMorpheme Ambiguous(int entry, int msa) =>
        Morph(entry, msa) with { SenseId = null, SenseStatus = ReadingSenseStatus.Ambiguous, SenseCandidates = [Id(900001), Id(900002)] };

    [Fact]
    public void ARowThatDiffersOnlyByRecordedIdsAndSensesNowListedIsAnEntryMergeAndAnyOtherDifferenceIsNot()
    {
        var merges = EntryMergeMap.From([Step(5, 6, [(11, 12)])]);
        var retired = Reading(Morph(1), Morph(5, msa: 11));
        Assert.Equal(ReadingMechanisms.EntryMerge, ReadingMechanisms.Classify(retired, Reading(Morph(1), Ambiguous(6, 12)), merges));
        Assert.Equal(ReadingMechanisms.Reanalysis, ReadingMechanisms.Classify(retired, Reading(Morph(1), Ambiguous(6, 12)), null));
        Assert.Equal(ReadingMechanisms.Reanalysis, ReadingMechanisms.Classify(retired, Reading(Morph(1), Ambiguous(7, 12)), merges));
        // A feature difference is never the merge's.
        Assert.Equal(ReadingMechanisms.Unclassified, ReadingMechanisms.Classify(retired,
            Reading(Morph(1), Morph(6, msa: 12) with { FeatureValues = [new(ReadingFeatureRole.Inflection, [Id(7)], [Id(9)])] }), merges));
        // An MSA the merge did not record is a retarget, not an entry merge.
        Assert.Equal(ReadingMechanisms.MsaRetarget, ReadingMechanisms.Classify(retired, Reading(Morph(1), Morph(6, msa: 9)), merges));
        Assert.Equal(ReadingMechanisms.AllomorphChange, ReadingMechanisms.Classify(retired, Reading(Morph(1), Morph(6, msa: 12, allomorph: 9)), merges));
        Assert.Equal(ReadingMechanisms.InflectionTypeChange, ReadingMechanisms.Classify(
            Reading(Morph(1), Morph(8, inflection: 1), Morph(5)), Reading(Morph(1), Morph(8, inflection: 2), Morph(6)), merges));
        Assert.Contains(ReadingMechanisms.EntryMerge, ReadingMechanisms.All);
    }

    [Fact]
    public void ChainsOfMergesResolveTransitivelyAndACycleDoesNotHang()
    {
        var chain = EntryMergeMap.From([Step(1, 2, [(10, 11)]), Step(2, 3, [(11, 12)])]);
        Assert.Equal(Id(3), chain.Map(Id(1)));
        Assert.Equal(Id(3), chain.Map(Id(2)));
        Assert.Equal(Id(9), chain.Map(Id(9)));
        Assert.Equal(Id(1012), chain.Msas[Id(1010)]);
        Assert.True(EntryMergeMap.From([Step(1, 1)]).IsEmpty);
        Assert.NotNull(EntryMergeMap.From([Step(1, 2), Step(2, 1)]).Map(Id(1)));
    }
}
