using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>The cause of a word's extra readings, the only-via syntax and the via counts, over small hand-built reading sets.</summary>
public sealed class ReadingCausesTests
{
    private const string A = "11111111-1111-1111-1111-111111111111";
    private const string B = "22222222-2222-2222-2222-222222222222";

    // One morph: id suffix doubles as form and analysis id; spans are by text and start.
    private static ReadingMorph M(string id, string text, int start, string? kind = null, string? msa = null) =>
        new("f" + id, msa ?? "m" + id, text, start, start < 0 ? -1 : start + text.Length, Kind: kind);

    private static WordReading R(params ReadingMorph[] morphs) => new(morphs);

    [Fact]
    public void ALexicalisedStemAgainstARootWithDerivationalAffixesIsLexicalisedVsDerived()
    {
        var lexicalised = R(M("stem", "tofauti", 0, MorphKinds.Stem), M("pl", "s", 7, MorphKinds.Inflectional));
        var derived = R(M("root", "tofaut", 0, MorphKinds.Stem), M("ish", "i", 6, MorphKinds.Derivational), M("pl", "s", 7, MorphKinds.Inflectional));
        Assert.Equal(ReadingCause.LexicalisedVsDerived, ReadingCause.Of([lexicalised, derived]));
        Assert.Equal(ReadingCause.LexicalisedVsDerived, ReadingCause.Of([derived, lexicalised]));
        Assert.False(ReadingCause.Benign(ReadingCause.LexicalisedVsDerived));
    }

    [Fact]
    public void AnInflectionalAffixInTheDerivedSideIsNotDerivationWhenClassesAreKnown()
    {
        var fused = R(M("stem", "ab", 0, MorphKinds.Stem));
        var split = R(M("root", "a", 0, MorphKinds.Stem), M("infl", "b", 1, MorphKinds.Inflectional));
        Assert.Equal(ReadingCause.CliticOrStemSplit, ReadingCause.Of([fused, split]));
    }

    [Fact]
    public void WithoutMorphClassesTheSpansAloneDecideLexicalisedVsDerived()
    {
        var lexicalised = R(M("stem", "ab", 0));
        var derived = R(M("root", "a", 0), M("x", "b", 1));
        Assert.Equal(ReadingCause.LexicalisedVsDerived, ReadingCause.Of([lexicalised, derived]));
        var unplaced = R(M("root", "a", -1), M("x", "b", -1));
        Assert.Equal(ReadingCause.Other, ReadingCause.Of([lexicalised, unplaced]));
    }

    [Fact]
    public void ADerivationOneReadingHasAndAnotherLacksIsADerivationInteraction()
    {
        // kila = ki + la + a null derivation, against ki + la without it: the lexical and null spans do not place.
        var plain = R(M("ki", "ki", 0, MorphKinds.Derivational), M("la", "la", 2, MorphKinds.Stem));
        var stacked = R(M("ki", "ki", 0, MorphKinds.Derivational), M("la", "la", 2, MorphKinds.Stem), M("null", "", -1, MorphKinds.Derivational));
        Assert.Equal(ReadingCause.DerivationInteraction, ReadingCause.Of([plain, stacked]));
        Assert.Contains(ReadingCause.DerivationInteraction, ReadingCause.All);
    }

    [Fact]
    public void TheSameMorphsInAnotherOrderAreReordered()
    {
        var first = R(M("root", "kul", 0), M("caus", "ish", 3), M("recp", "an", 5));
        var second = R(M("root", "kul", 0), M("recp", "an", 3), M("caus", "ish", 5));
        Assert.Equal(ReadingCause.SameMorphsReordered, ReadingCause.Of([first, second]));
    }

    [Fact]
    public void AffixesThatSpellTheSameWithDifferentAnalysesAreHomophonousAndBenign()
    {
        var subject = R(M("root", "pend", 0), M("a", "wa", 4, MorphKinds.Inflectional, msa: "sm"));
        var obj = R(M("root", "pend", 0), M("a", "wa", 4, MorphKinds.Inflectional, msa: "om"));
        Assert.Equal(ReadingCause.HomophonousAffix, ReadingCause.Of([subject, obj]));
        Assert.True(ReadingCause.Benign(ReadingCause.HomophonousAffix));
    }

    [Fact]
    public void MorphsOfUnknownClassAreNeverBenignSoARootHomographWithoutAProjectIsOther()
    {
        var first = R(M("x", "pend", 0, msa: "s1"));
        var second = R(M("x", "pend", 0, msa: "s2"));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Mixed), ReadingCause.Classify([first, second]));
        var half = R(M("x", "pend", 0, MorphKinds.Inflectional, msa: "s1"));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Mixed), ReadingCause.Classify([half, second]));
    }

    [Fact]
    public void DerivationalAffixesThatSpellAlikeAreNotBenign()
    {
        var first = R(M("root", "kul", 0), M("a", "ish", 3, MorphKinds.Derivational, msa: "d1"));
        var second = R(M("root", "kul", 0), M("a", "ish", 3, MorphKinds.Derivational, msa: "d2"));
        Assert.Equal(ReadingCause.SameSegmentation, ReadingCause.Of([first, second]));
        var mixed = R(M("root", "kul", 0), M("a", "ish", 3, MorphKinds.Inflectional, msa: "i1"));
        Assert.Equal(ReadingCause.SameSegmentation, ReadingCause.Of([first, mixed]));
    }

    [Fact]
    public void TheSameSegmentationWithADifferentStemEntryIsLabelledStems()
    {
        var first = R(M("x", "lubas", 0, MorphKinds.Stem, msa: "s1"));
        var second = R(M("x", "lubas", 0, MorphKinds.Stem, msa: "s2"));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Stems), ReadingCause.Classify([first, second]));
        Assert.False(ReadingCause.Benign(ReadingCause.SameSegmentation));
    }

    [Fact]
    public void TheSameSegmentationWithDifferentDerivationalAffixesIsLabelledAffixesAndStemPlusAffixIsMixed()
    {
        var first = R(M("root", "kul", 0, MorphKinds.Stem), M("a", "ish", 3, MorphKinds.Derivational, msa: "d1"));
        var second = R(M("root", "kul", 0, MorphKinds.Stem), M("a", "ish", 3, MorphKinds.Derivational, msa: "d2"));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Affixes), ReadingCause.Classify([first, second]));
        var both = R(M("root", "kul", 0, MorphKinds.Stem, msa: "s2"), M("a", "ish", 3, MorphKinds.Derivational, msa: "d2"));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Mixed), ReadingCause.Classify([first, both]));
    }

    [Fact]
    public void InflectionalHomophonesAreMoreSpecificThanTheSameSegmentation()
    {
        var subject = R(M("root", "pend", 0, MorphKinds.Stem), M("a", "wa", 4, MorphKinds.Inflectional, msa: "sm"));
        var obj = R(M("root", "pend", 0, MorphKinds.Stem), M("a", "wa", 4, MorphKinds.Inflectional, msa: "om"));
        Assert.Equal((ReadingCause.HomophonousAffix, null), ReadingCause.Classify([subject, obj]));
    }

    [Fact]
    public void ASingleStemAgainstAStemAndAShortMorphIsACliticOrStemSplit()
    {
        var whole = R(M("na", "na", 0, MorphKinds.Inflectional), M("tambug", "tambug", 2, MorphKinds.Stem));
        var split = R(M("na", "na", 0, MorphKinds.Inflectional), M("tambu", "tambu", 2, MorphKinds.Stem), M("g", "g", 7, MorphKinds.Stem));
        Assert.Equal((ReadingCause.CliticOrStemSplit, null), ReadingCause.Classify([whole, split]));
        Assert.Equal((ReadingCause.CliticOrStemSplit, null), ReadingCause.Classify([split, whole]));
    }

    [Fact]
    public void TheSameNumberOfMorphsCutAtDifferentPlacesIsABoundaryShift()
    {
        var first = R(M("mag", "mag", 0, MorphKinds.Inflectional), M("kama", "kama", 3, MorphKinds.Stem));
        var second = R(M("magka", "magka", 0, MorphKinds.Inflectional), M("ma", "ma", 5, MorphKinds.Stem));
        Assert.Equal((ReadingCause.BoundaryShift, null), ReadingCause.Classify([first, second]));
    }

    [Fact]
    public void ReadingsThatSegmentDifferentlyAndShareNoShapeStayOther()
    {
        var one = R(M("a", "ab", 0, MorphKinds.Stem));
        var three = R(M("b", "a", 0, MorphKinds.Stem), M("c", "b", 1, MorphKinds.Inflectional), M("d", "x", 2, MorphKinds.Stem));
        Assert.Equal(ReadingCause.Other, ReadingCause.Of([one, three]));
    }

    [Fact]
    public void TheSameMorphsAtDifferentSpansAreABoundaryShiftNotIdenticalReadings()
    {
        var first = R(M("mag", "mag", 0, MorphKinds.Inflectional), M("kama", "kama", 3, MorphKinds.Stem));
        var shifted = R(M("mag", "ma", 0, MorphKinds.Inflectional), M("kama", "gkama", 2, MorphKinds.Stem));
        Assert.Equal(ReadingCause.BoundaryShift, ReadingCause.Of([first, shifted]));
        Assert.NotEqual(ReadingCause.HomophonousAffix, ReadingCause.Of([first, shifted]));
    }

    [Fact]
    public void ReadingsWithNoPlacedSpansAreNeverSameSegmentationOrBoundaryShift()
    {
        var first = R(M("x", "pend", -1, MorphKinds.Stem, msa: "s1"));
        var second = R(M("x", "pend", -1, MorphKinds.Stem, msa: "s2"));
        Assert.Equal(ReadingCause.Other, ReadingCause.Of([first, second]));
        var cut = R(M("a", "pe", -1, MorphKinds.Stem), M("b", "nd", -1, MorphKinds.Stem));
        Assert.Equal(ReadingCause.Other, ReadingCause.Of([first, cut]));
        var placed = R(M("a", "pe", 0, MorphKinds.Stem), M("b", "nd", 2, MorphKinds.Stem));
        var other = R(M("c", "p", 0, MorphKinds.Stem), M("d", "end", 1, MorphKinds.Stem));
        Assert.Equal(ReadingCause.BoundaryShift, ReadingCause.Of([placed, other]));
        Assert.Equal(ReadingCause.Other, ReadingCause.Of([placed, cut]));
    }

    [Fact]
    public void StemAndAffixDifferencesAcrossDifferentPairsGiveTheMixedLabel()
    {
        var one = R(M("r", "kul", 0, MorphKinds.Stem, msa: "s1"), M("a", "ish", 3, MorphKinds.Derivational, msa: "d1"));
        var stems = R(M("r", "kul", 0, MorphKinds.Stem, msa: "s2"), M("a", "ish", 3, MorphKinds.Derivational, msa: "d1"));
        var affixes = R(M("r", "kul", 0, MorphKinds.Stem, msa: "s1"), M("a", "ish", 3, MorphKinds.Derivational, msa: "d2"));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Stems), ReadingCause.Classify([one, stems]));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Affixes), ReadingCause.Classify([one, affixes]));
        Assert.Equal((ReadingCause.SameSegmentation, ReadingCause.Mixed), ReadingCause.Classify([one, stems, affixes]));
    }

    [Fact]
    public void GroupsKeepTheirSubLabelsApartInPriorityOrderAndWriteDetailOnlyWhenPresent()
    {
        var stems = new WordReadings(ReadingStates.Parsed, [R(M("x", "lubas", 0, MorphKinds.Stem, msa: "s1")), R(M("x", "lubas", 0, MorphKinds.Stem, msa: "s2"))]);
        var mixed = new WordReadings(ReadingStates.Parsed, [R(M("x", "pend", 0, msa: "a")), R(M("x", "pend", 0, msa: "b"))]);
        var builder = new CauseGroupBuilder();
        builder.Add("mixedword", 1, mixed);
        builder.Add("lubas", 5, stems);
        var groups = builder.Build();
        Assert.Equal([ReadingCause.Mixed, ReadingCause.Stems], groups.Select(group => group.Detail));
        var json = System.Text.Json.JsonSerializer.Serialize(groups[1], new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"detail\":\"stems\"", json);
        var plain = new CauseGroup(ReadingCause.Other, false, 1, 1, groups[0].Example);
        Assert.DoesNotContain("detail", System.Text.Json.JsonSerializer.Serialize(plain, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void ADifferentStemWithTheSameSpellingIsNotHomophonousAffix()
    {
        var first = R(M("x", "pend", 0, MorphKinds.Stem, msa: "s1"));
        var second = R(M("x", "pend", 0, MorphKinds.Stem, msa: "s2"));
        Assert.NotEqual(ReadingCause.HomophonousAffix, ReadingCause.Of([first, second]));
    }

    [Fact]
    public void AMixOfHomophonousAndBoundaryDifferencesIsBoundaryShiftAndPriorityIsKept()
    {
        var one = R(M("root", "pend", 0), M("a", "wa", 4, msa: "sm"));
        var two = R(M("root", "pend", 0), M("a", "wa", 4, msa: "om"));
        var three = R(M("other", "pendw", 0), M("a", "a", 5));
        Assert.Equal(ReadingCause.BoundaryShift, ReadingCause.Of([one, two, three]));
        var fused = R(M("stem", "pendwa", 0));
        Assert.Equal(ReadingCause.LexicalisedVsDerived, ReadingCause.Of([one, two, fused]));
    }

    [Fact]
    public void IdenticalReadingsAloneAreOther()
    {
        var one = R(M("root", "pend", 0));
        Assert.Equal(ReadingCause.Other, ReadingCause.Of([one, one]));
    }

    [Fact]
    public void TheBuilderGroupsWordsInPriorityOrderWithTheMostFrequentWordAsExample()
    {
        var reordered = new WordReadings(ReadingStates.Parsed,
            [R(M("a", "x", 0), M("b", "y", 1)), R(M("b", "y", 0), M("a", "x", 1))]);
        var derived = new WordReadings(ReadingStates.Parsed, [R(M("s", "ab", 0)), R(M("r", "a", 0), M("d", "b", 1))]);
        var builder = new CauseGroupBuilder();
        builder.Add("xy", 3, reordered);
        builder.Add("yx", 9, reordered);
        builder.Add("ab", 1, derived);
        var groups = builder.Build();
        Assert.Equal([ReadingCause.LexicalisedVsDerived, ReadingCause.SameMorphsReordered], groups.Select(group => group.Cause));
        var second = groups[1];
        Assert.Equal((2, 12L, "yx"), (second.Words, second.Tokens, second.Example.Word));
        Assert.Equal(2, second.Example.Readings.Count);
        Assert.Equal(["x", "y"], second.Example.Readings[0].Morphs.Select(morph => morph.Text));
    }

    [Fact]
    public void OnlyViaNeedsAReadingAndEveryReadingUsingTheMorpheme()
    {
        var entry = new ReadingTarget("entry", A);
        var via = new ReadingMorph("f1", "m1", "a", 0, 1, Entry: A);
        var other = new ReadingMorph("f2", "m2", "a", 0, 1, Entry: B);
        var all = ViaCount.Of(new WordReadings(ReadingStates.Parsed, [R(via), R(via, other)]), [entry]);
        Assert.True(all.OnlyVia);
        var some = ViaCount.Of(new WordReadings(ReadingStates.Parsed, [R(via), R(other)]), [entry]);
        Assert.False(some.OnlyVia);
        Assert.Equal((2, 1, 1), (some.Readings, some.Via, some.Other));
        Assert.False(ViaCount.Of(new WordReadings(ReadingStates.None, []), [entry]).OnlyVia);
        Assert.Equal(0, ViaCount.Of(new WordReadings(ReadingStates.Parsed, [R(via)]), [new ReadingTarget("msa", A)]).Via);
    }

    [Theory]
    [InlineData("entry:" + A, "entry")]
    [InlineData("msa:" + A, "msa")]
    [InlineData("form:" + A, "form")]
    public void OnlyViaRoundTripsThroughTextAndJson(string body, string kind)
    {
        var expr = QueryExprText.Parse("only-via(" + body + ") and readings > 1");
        Assert.Equal("only-via(" + body + ") and readings > 1", QueryExprText.Print(expr));
        var and = Assert.IsType<QueryAnd>(expr);
        Assert.Equal(new QueryOnlyVia(kind, A), and.Items[0]);
        var document = new QueryDocument { From = "forms", Where = and.Items[0] };
        var json = document.ToJson();
        Assert.Contains("\"only-via\"", json);
        Assert.True(QueryDocument.TryParse(json, out var again, out _));
        Assert.Equal(and.Items[0], again.Where);
    }

    [Theory]
    [InlineData("only-via(foo)")]
    [InlineData("only-via(entry:not-a-guid)")]
    [InlineData("only-via(word:" + A + ")")]
    [InlineData("only-via(entry:" + A)]
    public void OnlyViaWithABadIdIsRefused(string text) => Assert.False(QueryExprText.TryParse(text, out _, out _));

    [Fact]
    public void OnlyViaLowersToASyntheticColumnAndIsFound()
    {
        var expr = QueryExprText.Parse("not only-via(msa:" + A + ")");
        Assert.Single(OnlyViaLowering.Find(expr));
        Assert.True(OnlyViaLowering.UsesReadings(expr));
        Assert.True(OnlyViaLowering.UsesReadings(QueryExprText.Parse("readings > 3")));
        Assert.False(OnlyViaLowering.UsesReadings(QueryExprText.Parse("tokens > 3")));
        var lowered = Assert.IsType<QueryNot>(OnlyViaLowering.Lower(expr));
        var field = Assert.IsType<QueryField>(lowered.Item);
        Assert.True(OnlyViaLowering.TryTarget(field.Field, out var target));
        Assert.Equal(new ReadingTarget("msa", A), target);
    }
}
