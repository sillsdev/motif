using System.Collections.Immutable;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Gdr;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>#1456: the gate and the Trial report accept a doubled word that fits an approved ambiguity pattern, and say which.</summary>
public sealed class AmbiguityPatternGateTests
{
    private static Guid G(int value) => new(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);

    private static string Id(int value) => CanonicalId.FromGuid(G(value)).Value;

    private static readonly Guid Section = G(5000);

    private static ReadingMorpheme Morph(int msa, bool stem) =>
        new(Id(msa + 1000), Id(900001), [], ReadingSenseStatus.Resolved, Id(msa), Id(msa + 2000), null, stem, null, []);

    // A Reading is the stem analysis 1 followed by the given affix analyses.
    private static ReadingSignature Reading(params int[] affixes) => new([Morph(1, true), .. affixes.Select(msa => Morph(msa, false))]);

    private static GdrPattern Pattern(int id, string state = GdrPattern.Ok, string by = "person", Guid? pos = null, params int[][] forms) =>
        new(G(id), Section, "Ambiguity: " + id, new GuidePatternBlock(by, by, DateTimeOffset.UnixEpoch, pos, null, null, "c1:0", "c1:0"),
            [.. forms.Select((form, index) => new GdrPatternForm(G(id * 10 + index), "f" + index, [.. form.Select(G)], null, []))], state, []);

    // The Baseline parsed the word one way; the Trial copy parses it every way given, so it is doubled.
    private static ReadingDeltaForm Doubled(string word, ReadingSignature before, params ReadingSignature[] after)
    {
        var forms = ReadingDeltaBuilder.Compute([new ReadingDeltaInput(word, word, false, [new ReadingCopy(before.Id, before)],
            [.. after.Select(item => new ReadingCopy(item.Id, item))])]);
        return forms.Single();
    }

    private static IReadOnlyList<ReadingDeltaForm> Mark(IReadOnlyList<ReadingDeltaForm> forms, IReadOnlyList<GdrPattern> patterns,
        IReadOnlySet<string>? contested = null, IReadOnlyDictionary<Guid, HashSet<Guid>>? carried = null) =>
        AmbiguityPatternCover.Mark(forms, GuidePatternMatcher.Of(patterns, carried), contested ?? new HashSet<string>());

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

        Assert.True(forms[0].Pattern!.Contested);
        Assert.False(forms[1].Pattern!.Contested);
        var held = Gate(forms, new TrialExpectations(), "fits", "also");

        Assert.Equal(ReadingExpectationStates.GateFailed, held.State);
        Assert.Equal(["fits"], Assert.Single(held.Sets.Single().Findings, item => item.Blocks).Words);
        var row = Assert.Single(held.Patterns!);
        Assert.Equal(1, row.Words);
        Assert.Equal(["fits"], row.Contested);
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
}
