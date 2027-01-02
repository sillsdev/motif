using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class ApprovedAnalysisTotalsTests
{
    private static string Id(int n) => CanonicalId.FromGuid(Guid.Parse($"00000000-0000-0000-0000-{n:D12}")).Value;

    private static readonly string F1 = Id(1);
    private static readonly string F2 = Id(2);
    private static readonly string F8 = Id(8);
    private static readonly string F9 = Id(9);
    private static readonly string M1 = Id(11);
    private static readonly string M2 = Id(12);
    private static readonly string M8 = Id(18);
    private static readonly string M9 = Id(19);
    private static readonly string MOther = Id(20);
    private static readonly string E1 = Id(101);
    private static readonly string E2 = Id(102);
    private static readonly string E8 = Id(108);
    private static readonly string E9 = Id(109);

    private static ParseWordEvidence Evidence(params ParseAnalysis[] analyses) =>
        new("pangloss.parse-analysis", 0, "word", 1, false, false, false, analyses, []);

    private static ParseAnalysis Analysis(string form, string msa, string entryId, bool isStem = true) =>
        new([new ParseMorph(form, msa, null, null)])
        {
            Signature = new ReadingSignature([new ReadingMorpheme(entryId, null, [], ReadingSenseStatus.Unresolved, msa, form, null, isStem, null, [])]),
        };

    private static ReviewAssertion Assertion(string id, ReferenceAuthority authority, string form, string msa) =>
        new(id, "digest", new ApprovedMorphology([new ApprovedMorph(form, msa, null, [])]),
            authority, "actor", "rev", Approved: true, WholeWordNegative: false, Eligible: true, []);

    [Fact]
    public void EmptyAssertionsReturnNull()
    {
        var acc = new ApprovedAnalysisAccumulator(_ => null, (_, _) => false);
        acc.Add("word", [], null, null);
        Assert.Null(acc.Build(null));
    }

    [Fact]
    public void SeparatesPersonAndAgentAuthoritiesAndTracksRootMatchAndReadingDensity()
    {
        var entryByForm = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [F1] = E1,
            [F2] = E2,
        };
        var acc = new ApprovedAnalysisAccumulator(
            m => m.Form is not null && entryByForm.TryGetValue(m.Form, out var id) ? id : null,
            (actual, expected) => actual.Morphs[0].Form == expected.Morphs[0].Form && actual.Morphs[0].Msa == expected.Morphs[0].Msa,
            mismatchesKept: 2);

        // Person word: exact fails after, root matches after, readings rise 1 -> 3.
        acc.Add("alpha",
            [Assertion("a1", ReferenceAuthority.Human, F1, M1)],
            Evidence(Analysis(F1, M1, E1)),
            Evidence(Analysis(F1, MOther, E1), Analysis(F9, M9, E9), Analysis(F8, M8, E8)));

        // Person word: unmatched after with higher uses should sort first.
        acc.Add("beta",
            [Assertion("a2", ReferenceAuthority.Human, F1, M1)],
            Evidence(),
            Evidence(Analysis(F9, M9, E9)));

        // Agent-only word: exact matches after, stays separate from Person.
        acc.Add("gamma",
            [Assertion("a3", ReferenceAuthority.SourceValidated, F2, M2)],
            Evidence(),
            Evidence(Analysis(F2, M2, E2)));

        var summary = acc.Build(new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["alpha"] = 5,
            ["beta"] = 42,
            ["gamma"] = 10,
        });

        Assert.NotNull(summary);
        Assert.NotNull(summary.Person);
        Assert.Equal(2, summary.Person.TotalWords);
        Assert.Equal(1, summary.Person.BeforeExactMatched);
        Assert.Equal(0, summary.Person.AfterExactMatched);
        Assert.Equal(1, summary.Person.BeforeRootMatched);
        Assert.Equal(1, summary.Person.AfterRootMatched);
        Assert.Equal(1.0, summary.Person.BeforeMeanReadings);
        Assert.Equal(2.0, summary.Person.AfterMeanReadings);
        Assert.Equal(2, summary.Person.MismatchedAfterWords);
        Assert.Equal(["beta", "alpha"], summary.Person.TopMismatches.Select(m => m.Word));
        Assert.False(summary.Person.TopMismatches[0].RootMatchedAfter);
        Assert.True(summary.Person.TopMismatches[1].RootMatchedAfter);

        Assert.NotNull(summary.Agent);
        Assert.Equal(1, summary.Agent.TotalWords);
        Assert.Equal(0, summary.Agent.BeforeExactMatched);
        Assert.Equal(1, summary.Agent.AfterExactMatched);
        Assert.Equal(0, summary.Agent.MismatchedAfterWords);
    }

    [Fact]
    public void AgentOnlyLeavesPersonNull()
    {
        var acc = new ApprovedAnalysisAccumulator(_ => E1, (_, _) => true);
        acc.Add("word", [Assertion("a1", ReferenceAuthority.SourceValidated, F1, M1)],
            Evidence(Analysis(F1, M1, E1)), Evidence(Analysis(F1, M1, E1)));

        var summary = acc.Build(null);
        Assert.NotNull(summary);
        Assert.Null(summary.Person);
        Assert.NotNull(summary.Agent);
    }
}
