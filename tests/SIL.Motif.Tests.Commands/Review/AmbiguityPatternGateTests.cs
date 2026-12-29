using System.Collections.Immutable;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Gdr;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>#1456: the gate and the Trial report accept a doubled word that fits an approved ambiguity pattern, and say which.</summary>
public sealed class AmbiguityPatternGateTests
{
    private static Guid G(int value) => new(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);

    internal static string Id(int value) => CanonicalId.FromGuid(G(value)).Value;

    private static readonly Guid Section = G(5000);

    private static ReadingMorpheme Morph(int msa, bool stem) =>
        new(Id(msa + 1000), Id(900001), [], ReadingSenseStatus.Resolved, Id(msa), Id(msa + 2000), null, stem, null, []);

    // A Reading is the stem analysis 1 followed by the given affix analyses.
    internal static ReadingSignature Reading(params int[] affixes) => new([Morph(1, true), .. affixes.Select(msa => Morph(msa, false))]);

    internal static GdrPattern Pattern(int id, string state = GdrPattern.Ok, string by = "person", Guid? pos = null, params int[][] forms) =>
        new(G(id), Section, "Ambiguity: " + id, new GuidePatternBlock(by, by, DateTimeOffset.UnixEpoch, pos, null, null, "c1:0", "c1:0", []),
            [.. forms.Select((form, index) => new GdrPatternForm(G(id * 10 + index), "f" + index, [.. form.Select(G)], null, []))], state, []);

    // The Baseline parsed the word one way; the Trial copy parses it every way given, so it is doubled.
    private static ReadingDeltaForm Doubled(string word, ReadingSignature before, params ReadingSignature[] after)
    {
        var forms = ReadingDeltaBuilder.Compute([new ReadingDeltaInput(word, word, false, [new ReadingCopy(before.Id, before)],
            [.. after.Select(item => new ReadingCopy(item.Id, item))])]);
        return forms.Single();
    }

    private static IReadOnlyList<ReadingDeltaForm> Mark(IReadOnlyList<ReadingDeltaForm> forms, IReadOnlyList<GdrPattern> patterns,
        IReadOnlySet<string>? disapproved = null, IReadOnlyDictionary<Guid, HashSet<Guid>>? carried = null) =>
        AmbiguityPatternCover.Mark(forms, GuidePatternMatcher.Of(patterns, carried), disapproved ?? new HashSet<string>());

    private static ReadingExpectationResult Gate(IReadOnlyList<ReadingDeltaForm> forms, TrialExpectations expectations, params string[] gold)
    {
        var counts = new ReadingDeltaCounts(forms.Count, forms.Count, 0, 0, 0, forms.Count(form => form.Classes.Contains(ReadingDeltaClasses.Doubled)),
            0, 0, 0, 0, 0);
        var marked = ReadingDeltaBuilder.MarkCompetingParses(forms, gold, StringComparer.Ordinal);
        ResolvedGateSet[] sets = gold.Length == 0 ? [] : [new ResolvedGateSet("gold", "reference", gold)];
        return TrialExpectationCheck.Evaluate(marked, counts, expectations, null, null, null, false, [],
            new TrialExpectationCheck.GateContext(sets, [])).Result;
    }

    [Fact]
    public void AFittingDoubleIsAcceptedCitingItsPatternAndANonFittingOneStaysFlagged()
    {
        // The pattern: -10 | -20 -30.
        var pattern = Pattern(7, forms: [[10], [20, 30]]);
        var fits = Doubled("fits", Reading(10), Reading(10), Reading(20, 30));
        var third = Doubled("third", Reading(10), Reading(10), Reading(20, 30), Reading(40));
        var other = Doubled("other", Reading(10), Reading(10), Reading(50));
        var forms = Mark([fits, third, other], [pattern]);

        Assert.Equal(Id(7), forms[0].Pattern!.PatternId);
        Assert.Equal(Id(5000), forms[0].Pattern!.Section);
        Assert.Null(forms[1].Pattern);
        Assert.Null(forms[2].Pattern);

        var held = Gate(forms, new TrialExpectations(MaxDoubled: 2, MaxDoubledFrac: 0.5), "fits", "third", "other");

        var finding = Assert.Single(held.Sets.Single().Findings, item => item.Kind == "new-competing-parse-pattern");
        Assert.False(finding.Blocks);
        Assert.Equal(["fits"], finding.Words);
        var flagged = Assert.Single(held.Sets.Single().Findings, item => item.Kind == "new-competing-parse");
        Assert.True(flagged.Blocks);
        Assert.Equal(["other", "third"], flagged.Words);
        Assert.Equal(3, held.Doubled);
        Assert.Equal(1, held.DoubledPatterned);
        var row = Assert.Single(held.Patterns!);
        Assert.Equal(("Ambiguity: 7", 1L), (row.Name, row.Words));
        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedCopyOfACoveredReadingIsStillADoubleNoPatternExcuses(bool beforeHasBoth)
    {
        var pattern = Pattern(7, forms: [[10], [20, 30]]);
        ReadingCopy Copy(ReadingSignature reading) => new(reading.Id, reading);
        var one = Reading(10);
        var two = Reading(20, 30);
        ReadingCopy[] before = beforeHasBoth ? [Copy(one), Copy(two)] : [Copy(one)];
        var word = ReadingDeltaBuilder.Compute([new ReadingDeltaInput("w", "w", false, before, [Copy(one), Copy(one), Copy(two)])]).Single();

        var forms = Mark([word], [pattern]);
        var held = Gate(forms, new TrialExpectations(MaxDoubled: 0, MaxDoubledFrac: 0), "w");

        Assert.Null(forms[0].Pattern);
        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Equal(0, held.DoubledPatterned);
    }

    [Fact]
    public void AWordAPatternAcceptsIsNeitherFlaggedNorCountedAgainstTheCapsAndStillShowsOnTheReport()
    {
        var forms = Mark([Doubled("fits", Reading(10), Reading(10), Reading(20, 30))], [Pattern(7, forms: [[10], [20, 30]])]);

        var held = Gate(forms, new TrialExpectations(MaxDoubled: 0, MaxDoubledFrac: 0), "fits");

        Assert.Equal(ReadingExpectationStates.Green, held.State);
        Assert.False(held.DoubledOverCap);
        Assert.Equal(1, held.Doubled);
        Assert.Equal(1, held.DoubledPatterned);
        Assert.Equal(["fits"], held.Patterns!.Single().Sample);
    }

    [Fact]
    public void WithoutAPatternTheSameDoubleStillFailsTheCap()
    {
        var held = Gate(Mark([Doubled("fits", Reading(10), Reading(10), Reading(20, 30))], []), new TrialExpectations(MaxDoubled: 0), "fits");

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Equal(0, held.DoubledPatterned);
        Assert.Null(held.Patterns);
    }

    [Fact]
    public void ThePatternIsMatchedByExactSetSoAnAlternativeShapeOrAnUnreadablePatternCoversNothing()
    {
        var word = Doubled("word", Reading(10), Reading(10), Reading(20, 30));

        Assert.Null(Mark([word], [Pattern(7, forms: [[10], [20]])])[0].Pattern);
        Assert.Null(Mark([word], [Pattern(7, GdrPattern.Retired, forms: [[10], [20, 30]])])[0].Pattern);
        Assert.Null(Mark([word], [Pattern(7, GdrPattern.DanglingState, forms: [[10], [20, 30]])])[0].Pattern);
        Assert.Null(Mark([word], [Pattern(7, GdrPattern.Unreadable, forms: [[10], [20, 30]])])[0].Pattern);
    }

    [Fact]
    public void TheSharedMorphsAreStrippedSoOneApprovedPatternCoversEveryWordThatReducesToIt()
    {
        var pattern = Pattern(7, forms: [[10], [20, 30]]);
        var a = Doubled("a", Reading(60, 10), Reading(60, 10), Reading(60, 20, 30));
        var b = Doubled("b", Reading(10), Reading(10), Reading(20, 30));

        var marked = Mark([a, b], [pattern]);

        Assert.All(marked, form => Assert.Equal(Id(7), form.Pattern!.PatternId));
    }

    [Fact]
    public void TheFormThatIsOnlyTheSharedMorphsMatchesAnEmptyAlternative()
    {
        var pattern = Pattern(7, forms: [[], [20]]);

        var marked = Mark([Doubled("zero", Reading(), Reading(), Reading(20))], [pattern]);

        Assert.Equal(Id(7), marked[0].Pattern!.PatternId);
    }

    [Fact]
    public void ADisapprovedAnalysisTakesTheWordOutOfThePatternWhichStaysAndTheWordStaysFlagged()
    {
        var pattern = Pattern(7, forms: [[10], [20, 30]]);
        var forms = Mark([Doubled("fits", Reading(10), Reading(10), Reading(20, 30)), Doubled("also", Reading(10), Reading(10), Reading(20, 30))],
            [pattern], new HashSet<string> { "fits" });

        Assert.True(forms[0].Pattern!.Disapproved);
        Assert.False(forms[1].Pattern!.Disapproved);
        var held = Gate(forms, new TrialExpectations(), "fits", "also");

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Equal(["fits"], Assert.Single(held.Sets.Single().Findings, item => item.Blocks).Words);
        var row = Assert.Single(held.Patterns!);
        Assert.Equal(1, row.Words);
        Assert.Equal(["fits"], row.Disapproved);
        Assert.Equal(1, held.DoubledPatterned);
    }

    [Theory]
    [InlineData("person")]
    [InlineData("agent")]
    public void APatternCountsWhoeverProposedItOnceItIsApplied(string by) =>
        Assert.NotNull(Mark([Doubled("fits", Reading(10), Reading(10), Reading(20, 30))], [Pattern(7, by: by, forms: [[10], [20, 30]])])[0].Pattern);

    [Fact]
    public void ANarrowedPatternCoversAWordOnlyWhenItsHeadIsInTheNamedCategory()
    {
        var pattern = Pattern(7, pos: G(900), forms: [[10], [20, 30]]);
        var word = Doubled("fits", Reading(10), Reading(10), Reading(20, 30));
        Assert.Equal(Id(7), Mark([word], [pattern], carried: new Dictionary<Guid, HashSet<Guid>> { [G(900)] = [G(1)] })[0].Pattern!.PatternId);
        Assert.Null(Mark([word], [pattern], carried: new Dictionary<Guid, HashSet<Guid>> { [G(900)] = [G(2)] })[0].Pattern);
        Assert.Null(Mark([word], [pattern])[0].Pattern);
    }

    [Fact]
    public void TwoPatternsWithTheSameFormsAnswerWithTheLowerIdSoTheCitationIsStable()
    {
        var marked = Mark([Doubled("fits", Reading(10), Reading(10), Reading(20, 30))],
            [Pattern(9, forms: [[10], [20, 30]]), Pattern(7, forms: [[10], [20, 30]])]);

        Assert.Equal(Id(7), marked[0].Pattern!.PatternId);
    }

    // The stem 1 and one affix analysis; the variants differ in allomorph, inflection type or entry only.
    private static ReadingSignature Variant(int affix, int allomorph, string? inflectionType = null, int entry = 0) => new([Morph(1, true),
        new ReadingMorpheme(Id(affix + 1000 + entry), Id(900001), [], ReadingSenseStatus.Resolved, Id(affix), Id(affix + 2000 + allomorph * 10000),
            inflectionType, false, null, [])]);

    private static ReadingDeltaForm DoubledFrom(string word, ReadingSignature[] before, params ReadingSignature[] after) =>
        ReadingDeltaBuilder.Compute([new ReadingDeltaInput(word, word, false, [.. before.Select(item => new ReadingCopy(item.Id, item))],
            [.. after.Select(item => new ReadingCopy(item.Id, item))])]).Single();

    [Theory]
    [InlineData("allomorph")]
    [InlineData("inflection-type")]
    [InlineData("variant-entry")]
    public void AThirdReadingThatDiffersOnlyBelowTheAnalysisLeavesTheWordFlaggedEvenWhenItsSetWasCoveredBefore(string difference)
    {
        var pattern = Pattern(7, forms: [[10], [20]]);
        var x1 = Variant(10, 0);
        var x2 = difference switch
        {
            "allomorph" => Variant(10, 1),
            "inflection-type" => Variant(10, 0, Id(777)),
            _ => Variant(10, 0, entry: 5),
        };
        var y = Variant(20, 0);

        // Before {x1, y} the word fitted and a third reading of x is added; the next had one reading before.
        var added = Mark([DoubledFrom("probe", [x1, y], x1, x2, y)], [pattern])[0];
        var fromOne = Mark([DoubledFrom("probe", [x1], x1, x2, y)], [pattern])[0];
        var fitted = Mark([DoubledFrom("fit", [x1], x1, y)], [pattern])[0];

        Assert.Null(added.Pattern);
        Assert.Null(fromOne.Pattern);
        Assert.NotNull(fitted.Pattern);
        foreach (var form in new[] { added, fromOne })
        {
            var held = Gate([form], new TrialExpectations(MaxDoubled: 0, MaxDoubledFrac: 0), "probe");
            Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
            Assert.Equal(0, held.DoubledPatterned);
        }
    }

    [Fact]
    public void TheSameMatcherLeavesTheWordUncoveredOnTheReadSide()
    {
        var pattern = Pattern(7, forms: [[10], [20]]);
        var matcher = GuidePatternMatcher.Of([pattern]);
        WordReading Read(ReadingSignature signature) => new([.. signature.Morphemes.Select(morpheme => new SIL.Motif.Contract.Query.Readings.ReadingMorph(
            morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", SIL.Motif.Contract.Query.Readings.MorphPlace.NotRecorded, Entry: morpheme.EntryId,
            Kind: (morpheme.IsStem ? SIL.Motif.Contract.Query.Readings.MorphKinds.Stem : SIL.Motif.Contract.Query.Readings.MorphKinds.Inflectional)))]);

        Assert.Single(matcher.Cover([Read(Variant(10, 0)), Read(Variant(20, 0))]));
        Assert.Empty(matcher.Cover([Read(Variant(10, 0)), Read(Variant(10, 1)), Read(Variant(20, 0))]));
    }

    [Fact]
    public void ACoveredWordRaisesNoNewlyDoubledAlertAndIsNotSlop()
    {
        var pattern = Pattern(7, forms: [[10], [20, 30]]);
        var plain = Doubled("fits", Reading(10), Reading(10), Reading(20, 30));
        var covered = Mark([plain], [pattern]);

        var open = ReadingAlertTable.Evaluate([plain], 1, _ => SIL.Motif.Host.HandAnalysis.WordOpinions.None, _ => false, slop: 0);
        var excused = ReadingAlertTable.Evaluate(covered, 1, _ => SIL.Motif.Host.HandAnalysis.WordOpinions.None, _ => false, slop: 0);

        Assert.Equal(1, open.Alerts.Summary.Kinds[ReadingAlertKinds.NewlyDoubled]);
        Assert.Equal(0, excused.Alerts.Summary.Kinds[ReadingAlertKinds.NewlyDoubled]);
        Assert.Equal(0, excused.Alerts.Summary.DoubledWords);
    }

    [Fact]
    public void AWordWithAPersonsDisapprovedReadingStillRaisesItsAlertInsideAPattern()
    {
        var pattern = Pattern(7, forms: [[10], [20, 30]]);
        var covered = Mark([Doubled("fits", Reading(10), Reading(10), Reading(20, 30))], [pattern], new HashSet<string> { "fits" });

        var result = ReadingAlertTable.Evaluate(covered, 1, _ => SIL.Motif.Host.HandAnalysis.WordOpinions.None, _ => false, slop: 0);

        Assert.Equal(1, result.Alerts.Summary.Kinds[ReadingAlertKinds.NewlyDoubled]);
    }

    [Fact]
    public void TheReportRowCountsWhatThePatternCoveredInTheBaselineAndWhatIsNewToIt()
    {
        var pattern = Pattern(7, forms: [[10], [20]]);
        // "old" was parsed both ways before, so the pattern covered it; "fresh" had one reading.
        ReadingCopy Copy(ReadingSignature reading) => new(reading.Id, reading);
        var old = ReadingDeltaBuilder.Compute([new ReadingDeltaInput("old", "old", false, [Copy(Reading(10)), Copy(Reading(20))],
            [Copy(Reading(10)), Copy(Reading(20))])]).Single() with { Classes = new HashSet<string> { ReadingDeltaClasses.Doubled } };
        var fresh = Doubled("fresh", Reading(10), Reading(10), Reading(20));

        var held = Gate(Mark([old, fresh], [pattern]), new TrialExpectations(MaxDoubled: 5));

        var row = Assert.Single(held.Patterns!);
        Assert.Equal((2L, 1L, 1L), (row.Words, row.Before, row.New));
    }

    private static SIL.Motif.Host.HandAnalysis.WordOpinions Opinions(ReadingSignature[]? humanApproved = null, ReadingSignature[]? humanDisapproved = null,
        ReadingSignature[]? assistantDisapproved = null) =>
        new([.. humanApproved ?? []], [.. humanDisapproved ?? []], [], [.. assistantDisapproved ?? []], false);

    [Fact]
    public void AnObjectionAloneStopsExcusalAndAPersonsApprovedOnThatReadingOverridesItWhileADisapprovedAlwaysBlocks()
    {
        var one = Reading(10);
        var two = Reading(20);
        Assert.True(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(assistantDisapproved: [one])]));
        Assert.False(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(humanApproved: [one], assistantDisapproved: [one])]));
        Assert.True(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(humanApproved: [two], assistantDisapproved: [one])]));
        Assert.True(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(humanApproved: [one], humanDisapproved: [one], assistantDisapproved: [one])]));
        Assert.True(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(humanDisapproved: [one])]));
        Assert.False(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(humanApproved: [one])]));
    }

    [Fact]
    public void ApprovalOnOneSpellingOverridesAnObjectionOnItsLowerCaseSpelling() =>
        Assert.False(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Disputed([Opinions(humanApproved: [Reading(10)]), Opinions(assistantDisapproved: [Reading(10)])]));
}
