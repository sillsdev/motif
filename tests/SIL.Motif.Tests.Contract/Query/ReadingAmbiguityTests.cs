using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>The reading-difference signature of a doubled word: the shared morphs removed, each reading's rest as form.gloss, in canonical order.</summary>
public sealed class ReadingAmbiguityTests
{
    private static ReadingMorph M(string msa, string text, int start, string kind, string? gloss, string? entry = null, string? form = null) =>
        new(form ?? "f" + msa, msa, text, new MorphPlace.Placed([new MorphSpan(start, start + text.Length)]), Entry: entry,
            Lexicon: new MorphLexicon(true, Kind: kind, Senses: gloss is null ? [] : [new LexiconSense(msa + "-s", new Dictionary<string, string?> { ["en"] = gloss })], GlossWritingSystem: "en"));

    private static WordReading R(params ReadingMorph[] morphs) => new(morphs);

    private static ReadingMorph Stem(string entry, string gloss = "run") => M("msa-" + entry, "kul", 0, MorphKinds.Stem, gloss, entry);

    [Fact]
    public void AHomophonousAffixLeavesOnlyTheTwoAnalyses()
    {
        var sm = R(Stem("e1"), M("sm", "ttt", 3, MorphKinds.Inflectional, "1SG.POSS"));
        var om = R(Stem("e1"), M("om", "ttt", 3, MorphKinds.Inflectional, "2SG.OBJ"));
        Assert.Equal("ttt.2SG.OBJ | ttt.1SG.POSS", ReadingAmbiguity.Signature([sm, om]));
        Assert.Equal("ttt.2SG.OBJ | ttt.1SG.POSS", ReadingAmbiguity.Signature([om, sm]));
        Assert.Equal(ReadingCause.HomophonousAffix, ReadingCause.Of([sm, om]));
    }

    [Fact]
    public void TheSameSegmentationWithDifferentStemsLeavesTheStems()
    {
        var one = R(Stem("e1", "run"), M("pl", "t", 3, MorphKinds.Inflectional, "PL"));
        var two = R(Stem("e2", "wall"), M("pl", "t", 3, MorphKinds.Inflectional, "PL"));
        var signature = ReadingAmbiguity.Signature([one, two]);
        Assert.Equal("kul.run | kul.wall", signature);
        Assert.Equal(["e1/msa-e1", "e2/msa-e2"], ReadingColumns.Values(new WordReadings("parsed", [two, one]), ReadingColumns.AmbiguityIds));
    }

    [Fact]
    public void ThreeReadingsGiveOneAlternativeEachAndAnEmptyOneIsShown()
    {
        var plain = R(Stem("e1"));
        var gen = R(Stem("e1"), M("gen", "tt", 3, MorphKinds.Inflectional, "GEN"));
        var genPl = R(Stem("e1"), M("gen", "tt", 3, MorphKinds.Inflectional, "GEN"), M("pl", "t", 5, MorphKinds.Inflectional, "PL"));
        Assert.Equal("tt.GEN | tt.GEN t.PL | " + ReadingAmbiguity.Nothing, ReadingAmbiguity.Signature([genPl, plain, gen]));
        Assert.Equal(3, ReadingAmbiguity.Of([genPl, plain, gen]).Count);
    }

    [Fact]
    public void TheOrderFollowsTheIdsSoARenamedGlossKeepsTheKey()
    {
        WordReading Of(string aGloss, string bGloss) => R(Stem("e1"), M("m-a", "ttt", 3, MorphKinds.Inflectional, aGloss));
        WordReading Other(string gloss) => R(Stem("e1"), M("m-b", "ttt", 3, MorphKinds.Inflectional, gloss));
        var before = new WordReadings("parsed", [Of("AAA", ""), Other("ZZZ")]);
        var after = new WordReadings("parsed", [Of("ZZZ", ""), Other("AAA")]);
        Assert.Equal("ttt.AAA | ttt.ZZZ", ReadingColumns.Values(before, ReadingColumns.Ambiguity)[0]);
        Assert.Equal("ttt.ZZZ | ttt.AAA", ReadingColumns.Values(after, ReadingColumns.Ambiguity)[0]);
        Assert.Equal(ReadingColumns.Values(before, ReadingColumns.AmbiguityIds), ReadingColumns.Values(after, ReadingColumns.AmbiguityIds));
        Assert.Equal(["m-a", "m-b"], ReadingColumns.Values(before, ReadingColumns.AmbiguityIds));
    }

    [Fact]
    public void AMorphAtADifferentSpanIsNotShared()
    {
        var early = R(Stem("e1"), M("pl", "t", 3, MorphKinds.Inflectional, "PL"));
        var late = R(Stem("e1"), M("pl", "t", 4, MorphKinds.Inflectional, "PL"));
        Assert.Equal("t.PL | t.PL", ReadingAmbiguity.Signature([early, late]));
    }

    [Fact]
    public void FewerThanTwoReadingsOrAllomorphOnlyDifferencesHaveNoSignature()
    {
        var one = R(Stem("e1"));
        Assert.Equal("", ReadingAmbiguity.Signature([one]));
        Assert.Empty(ReadingColumns.Values(new WordReadings("parsed", [one]), ReadingColumns.Ambiguity));
        var other = R(M("msa-e1", "kul", 0, MorphKinds.Stem, "run", "e1", form: "other-allomorph"));
        Assert.Equal("", ReadingAmbiguity.Signature([one, other]));
    }

    [Fact]
    public void TheColumnValueIsTheSignatureAndEqualDifferencesGroupTogether()
    {
        var first = new WordReadings("parsed", [R(Stem("e1"), M("sm", "ttt", 3, MorphKinds.Inflectional, "1SG")), R(Stem("e1"), M("om", "ttt", 3, MorphKinds.Inflectional, "2SG"))]);
        var second = new WordReadings("parsed", [R(Stem("e9"), M("om", "ttt", 3, MorphKinds.Inflectional, "2SG")), R(Stem("e9"), M("sm", "ttt", 3, MorphKinds.Inflectional, "1SG"))]);
        Assert.Equal(ReadingColumns.Values(first, ReadingColumns.Ambiguity), ReadingColumns.Values(second, ReadingColumns.Ambiguity));
        Assert.Equal(["ttt.2SG | ttt.1SG"], ReadingColumns.Values(first, ReadingColumns.Ambiguity));
        Assert.True(ReadingColumns.IsColumn("ambiguity") && ReadingColumns.IsColumn("ambiguity.ids"));
    }
}
