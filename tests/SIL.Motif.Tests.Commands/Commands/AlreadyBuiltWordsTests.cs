using SIL.Motif.Commands.Queries;
using Xunit;
using Judgement = SIL.Motif.Commands.Queries.AlreadyBuiltWords.Judgement;
using Morpheme = SIL.Motif.Commands.Queries.AlreadyBuiltWords.Morpheme;
using Role = SIL.Motif.Commands.Queries.AlreadyBuiltWords.Role;

namespace SIL.Motif.Tests.Commands;

/// <summary>Which readings of a complex form show that the grammar already builds it.</summary>
public sealed class AlreadyBuiltWordsTests
{
    private static readonly Guid New = Guid.NewGuid(), A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid();
    private static readonly Guid Noun = Guid.NewGuid(), Verb = Guid.NewGuid();

    private static Morpheme Stem(Guid entry, Guid? category) => new(entry, Role.Stem, category);

    private static Morpheme Affix(Guid entry, Role role, Guid? makes = null) => new(entry, role, makes);

    private static Judgement Judge(Guid[] components, Guid? category, params Morpheme[] reading) =>
        AlreadyBuiltWords.Judge(New, components, category, reading);

    [Fact]
    public void ANounMadeFromAVerbAloneIsNotBuiltByTheVerb() =>
        Assert.Equal(Judgement.NotBuilt, Judge([A], Noun, Stem(A, Verb)));

    [Fact]
    public void AnExtraDerivationalUnclassifiedOrStemMorphemeIsNoMatch()
    {
        Assert.Equal(Judgement.NotBuilt, Judge([A, B], Noun, Stem(A, Noun), Affix(B, Role.Other), Affix(C, Role.Derivational, Noun)));
        Assert.Equal(Judgement.NotBuilt, Judge([A], Noun, Stem(A, Noun), Affix(C, Role.Other)));
        Assert.Equal(Judgement.NotBuilt, Judge([A, B], Noun, Stem(A, Noun), Stem(B, Noun), Stem(C, Noun)));
    }

    [Fact]
    public void AnExtraInflectionalAffixStillMatches() =>
        Assert.Equal(Judgement.Built,
            Judge([A, B], Noun, Affix(C, Role.Inflectional), Stem(A, Verb), Affix(B, Role.Derivational, Noun)));

    [Fact]
    public void AComponentNamedTwiceIsNeededTwice()
    {
        Assert.Equal(Judgement.NotBuilt, Judge([A, A], Noun, Stem(A, Noun)));
        Assert.Equal(Judgement.Built, Judge([A, A], Noun, Stem(A, Noun), Stem(A, Noun)));
    }

    [Fact]
    public void AHomographReadFromOtherEntriesOrTheNewEntryItselfIsNoMatch()
    {
        Assert.Equal(Judgement.NotBuilt, Judge([A, B], Noun, Stem(C, Noun)));
        Assert.Equal(Judgement.NotBuilt, Judge([A], Noun, Stem(New, Noun)));
    }

    [Fact]
    public void AnUnknownCategoryOnEitherSideIsNotAMatch()
    {
        Assert.Equal(Judgement.CategoryUnknown, Judge([A], null, Stem(A, Noun)));
        Assert.Equal(Judgement.CategoryUnknown, Judge([A], Noun, Stem(A, null)));
        Assert.Equal(Judgement.CategoryUnknown, Judge([A, B], Noun, Stem(A, Noun), Stem(B, Verb)));
    }

    [Fact]
    public void ADerivationalAffixWithNoToCategoryKeepsTheBasesCategory() =>
        Assert.Equal(Judgement.Built, Judge([A, B], Noun, Stem(A, Noun), Affix(B, Role.Derivational)));

    [Fact]
    public void AParentOrSubcategoryIsToldAsRelatedNotPassed() =>
        Assert.Equal(Judgement.RelatedCategory,
            AlreadyBuiltWords.Judge(New, [A], Noun, [Stem(A, Verb)], (_, _) => true));

    [Fact]
    public void EveryCategoryOfTheNewEntryMustBeBuilt()
    {
        IReadOnlyList<Morpheme>[] noun = [[Stem(A, Noun)]];

        Assert.Equal((Judgement.NotBuilt, -1), AlreadyBuiltWords.Decide(New, [A], [Noun, Verb], noun));
        Assert.Equal((Judgement.Built, 0),
            AlreadyBuiltWords.Decide(New, [A], [Noun, Verb], [noun[0], [Stem(A, Verb)]]));
    }

    [Fact]
    public void EachReasonNotToParseIsNamed()
    {
        Assert.Equal(AlreadyBuiltWords.NoDefaultVernacularForm, AlreadyBuiltWords.WhyNotJudged(null, false));
        Assert.Equal(AlreadyBuiltWords.Phrase, AlreadyBuiltWords.WhyNotJudged("give up", false));
        Assert.Equal(AlreadyBuiltWords.AbstractComponent, AlreadyBuiltWords.WhyNotJudged("word", true));
        Assert.Null(AlreadyBuiltWords.WhyNotJudged("word", false));
    }

    [Fact]
    public void WordsPastTheChecksLimitAreMarkedNotDropped()
    {
        AlreadyBuiltWords.Added Word(string form, string? why = null) => new(form, null!, [], why);

        var capped = AlreadyBuiltWords.Cap([Word("a"), Word("b c", AlreadyBuiltWords.Phrase), Word("d"), Word("e")], 2);

        Assert.Equal([null, AlreadyBuiltWords.Phrase, null, AlreadyBuiltWords.OverLimit], capped.Select(word => word.NotJudged));
    }

    [Fact]
    public void AnUnfinishedSearchIsToldAndAnUnsegmentableWordIsNot()
    {
        Assert.Equal("capped", AlreadyBuiltWords.Unfinished([null, "capped"]));
        Assert.Null(AlreadyBuiltWords.Unfinished([null, "not-segmentable"]));
    }
}
