using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class LostReadingKindTests
{
    [Fact]
    public void ADuplicateHasTheSameEntriesSensesAndGrammaticalInformation() =>
        Assert.Equal(TrialChangeKind.DuplicateGone,
            Kind([Stem(), Affix(allomorph: "a1")], [Stem(), Affix(allomorph: "a2")]));

    [Fact]
    public void ReadingsThatDifferOnlyInAnAffixsGrammaticalInformationAreNotDuplicates()
    {
        Assert.Equal(TrialChangeKind.OtherGrammar,
            Kind([Stem(), Affix(msa: "first-person")], [Stem(), Affix(msa: "second-person")]));
        Assert.Equal(TrialChangeKind.OtherGrammar,
            Kind([Stem(), Affix(value: "past")], [Stem(), Affix(value: "present")]));
    }

    [Fact]
    public void AnotherSenseOfTheSameEntriesIsAnotherMeaning() =>
        Assert.Equal(TrialChangeKind.AnotherMeaning, Kind([Stem(sense: "s1")], [Stem(sense: "s2")]));

    [Fact]
    public void NoReadingWithTheSameEntriesIsAReadingGone() =>
        Assert.Equal(TrialChangeKind.ReadingGone, Kind([Stem()], [Stem(entry: "other")]));

    [Fact]
    public void AReadingThatFitsTwoKindsTakesTheMoreSeriousOne()
    {
        // One remaining reading has another sense, another has the same senses with other grammatical information.
        var lost = new[] { Signature([Stem(), Affix(msa: "m1")]) };
        var current = new[]
        {
            Signature([Stem(sense: "s2"), Affix(msa: "m1")]), Signature([Stem(), Affix(msa: "m2")]),
        };
        Assert.Equal(TrialChangeKind.OtherGrammar, LostReadingKinds.Of(lost, current));
        Assert.Equal(TrialChangeKind.ReadingGone,
            LostReadingKinds.Of([.. lost, Signature([Stem(entry: "other")])], current));
    }

    private static TrialChangeKind Kind(ReadingMorpheme[] lost, ReadingMorpheme[] current) =>
        LostReadingKinds.Of([Signature(lost)], [Signature(current)]);

    private static ReadingSignature Signature(ReadingMorpheme[] morphemes) => new([.. morphemes]);

    private static string Id(string name) =>
        CanonicalId.FromGuid(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(name))[..16])).Value;

    private static ReadingMorpheme Stem(string entry = "stem", string sense = "s1") =>
        new(Id(entry), Id(sense), [], ReadingSenseStatus.Resolved, Id("stem-msa"), Id("stem-allomorph"), null, true, null, []);

    private static ReadingMorpheme Affix(string msa = "msa", string allomorph = "a1", string? value = null) =>
        new(Id("affix"), Id("affix-sense"), [], ReadingSenseStatus.Resolved, Id(msa), Id(allomorph), null, false, null,
            value is null ? [] : [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id("tense")], [Id(value)])]);
}
