using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>The Trial report keeps an approved analysis that a declared retarget carries to another allomorph.</summary>
public sealed class DeclaredRetargetReportTests
{
    private const string Stem = "11111111-1111-1111-1111-111111111111";
    private const string Msa = "22222222-2222-2222-2222-222222222222";
    private const string Retired = "33333333-3333-3333-3333-333333333333";
    private const string Replacement = "44444444-4444-4444-4444-444444444444";
    private const string Other = "55555555-5555-5555-5555-555555555555";

    private static ParseWordEvidence Parse(string suffix) => new(ParseMorphEvidence.Schema, ParseMorphEvidence.SchemaVersion,
        "tubta", 1, false, false, false,
        [new ParseAnalysis([new ParseMorph(Stem, Msa, null, null), new ParseMorph(suffix, Msa, null, null)])], []);

    private static ReviewCaseDelta Compare(string after)
    {
        var approved = new ApprovedMorphology([new(Stem, Msa, null, ["tub"]), new(Retired, Msa, null, ["ta"])]);
        var retargets = new DeclaredRetargets(new Dictionary<string, IReadOnlyDictionary<int, DeclaredRetarget>>
        {
            ["analysis"] = new Dictionary<int, DeclaredRetarget> { [1] = new(Retired, Replacement) },
        });
        var assertion = new ReviewAssertion("analysis", "reading", approved, ReferenceAuthority.Human, "actor",
            "revision", true, false, true, []);
        return ReviewCaseClassifier.Compare(new ReviewCaseFacts("case", "word", "tubta", "fr", Parse(Retired),
            Parse(after), [assertion], [])
        {
            IdentityAvailable = true,
            Retargeted = new Dictionary<string, ApprovedMorphology>
            {
                ["analysis"] = retargets.Retargeted("analysis", approved)!,
            },
        });
    }

    [Fact]
    public void TheRetargetedReadingCountsAsTheApprovedOne()
    {
        var delta = Compare(Replacement);

        Assert.False(delta.NewApprovedLoss);
        Assert.Empty(delta.ReadingLosses);
        Assert.Equal(["analysis"], delta.After.MatchedExpectationIds);
    }

    [Fact]
    public void AnyOtherReadingIsStillALoss() => Assert.True(Compare(Other).NewApprovedLoss);
}
