using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class TrialGateEvidenceTests
{
    private const string Approval = "approved-1";

    private static ReviewAssertion Approved() => new(Approval, "id", null, default, "actor", "rev", true, false, true, []);

    private static string Ids(string text) =>
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToString("D");

    private static ReadingRow Row(Side side, string digest, bool approved, bool exact = true) =>
        new(exact ? digest : null, side, exact ? IdentityState.Exact : IdentityState.Unavailable, [new Morph(Ids(digest), Ids("msa"), [], "", "")], true,
            approved ? [Approval] : [], []);

    private static ReviewCaseDelta Case(string word, bool approved, params ReadingRow[] rows) => Case(word, approved, null, rows);

    private static ReviewCaseDelta Case(string word, bool approved, string? role, params ReadingRow[] rows) =>
        new("case-" + word, word, word, "ws", false, false, false, [], [],
            role is null ? [] : [new ReviewMembership("set", "case-" + word, role, 1, null, null, [])], [])
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = true },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = true },
            Assertions = approved ? [Approved()] : [],
            Readings = rows,
        };

    private static IReadOnlyList<string> Held(ReviewCaseDelta item)
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(item, new HashSet<string> { "set" });
        return evidence.HeldWords;
    }

    [Fact]
    public void AnApprovedWordWithSeveralReadingsBeforeThatGainsAnUnapprovedOneIsHeld() =>
        Assert.Equal(["w"], Held(Case("w", true,
            Row(Side.Before, "a", true), Row(Side.Before, "b", false),
            Row(Side.After, "a", true), Row(Side.After, "b", false), Row(Side.After, "c", false))));

    [Fact]
    public void AnApprovedWordThatParsedNothingAndNowGivesItsApprovedReadingPlusAnExtraIsGainedAndNotHeld() =>
        Assert.Empty(Held(Case("w", true, Row(Side.After, "a", true), Row(Side.After, "b", false))));

    [Fact]
    public void AnApprovedWordThatGainsOnlyItsApprovedReadingIsNotHeld() =>
        Assert.Empty(Held(Case("w", true, Row(Side.After, "a", true))));

    [Theory]
    [InlineData("reference", true)]
    [InlineData("regression", true)]
    [InlineData("control", false)]
    [InlineData(null, false)]
    public void AnUnapprovedWordThatDoublesIsHeldOnlyWhenItIsInAGoldSet(string? role, bool held) =>
        Assert.Equal(held ? ["w"] : [], Held(Case("w", false, role,
            Row(Side.Before, "a", false), Row(Side.After, "a", false), Row(Side.After, "b", false))));

    [Fact]
    public void AGoldSetThatIsNotDeclaredHoldsNothingAndNoDeclaredSetsHoldsNothing()
    {
        var item = Case("w", false, "reference", Row(Side.Before, "a", false), Row(Side.After, "a", false), Row(Side.After, "b", false));
        foreach (var declared in new IReadOnlySet<string>?[] { new HashSet<string> { "other" }, null })
        {
            var evidence = new TrialGateEvidence();
            evidence.Add(item, declared);
            Assert.Empty(evidence.HeldWords);
        }
    }

    [Fact]
    public void AGoldWordWithNoApprovalThatKeepsAReadingRetiresAnotherAndGainsMoreIsHeldWhenEveryReadingIsExact() =>
        Assert.Equal(["w"], Held(Case("w", false, "reference",
            Row(Side.Before, "a", false), Row(Side.Before, "k", false),
            Row(Side.After, "k", false), Row(Side.After, "b", false), Row(Side.After, "c", false))));

    [Fact]
    public void AGoldWordWhoseEveryReadingIsReplacedIsNotHeldAndKeepsTheUndecidedResult()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false, "reference", Row(Side.Before, "a", false), Row(Side.After, "b", false), Row(Side.After, "c", false)),
            new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.True(evidence.HoldIdentityUnavailable);
        Assert.Equal(["w"], evidence.HoldUndecidedWords);
    }

    [Fact]
    public void AWordWithNoApprovalIsNeverHeld() =>
        Assert.Empty(Held(Case("w", false, Row(Side.Before, "a", false), Row(Side.After, "a", false), Row(Side.After, "b", false))));

    [Fact]
    public void ARetirementWithANetGainOfExactReadingsIsHeld() =>
        Assert.Equal(["w"], Held(Case("w", true,
            Row(Side.Before, "a", true), Row(Side.Before, "b", false),
            Row(Side.After, "a", true), Row(Side.After, "c", false), Row(Side.After, "d", false))));

    [Fact]
    public void AnUnsignedUnapprovedReadingThatMayBeNewLeavesTheHoldUndecidedAndNotHeld()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", true, Row(Side.Before, "a", true), Row(Side.After, "a", true), Row(Side.After, "x", false, exact: false)),
            new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.True(evidence.HoldIdentityUnavailable);
        Assert.Equal(["w"], evidence.HoldUndecidedWords);
    }

    [Fact]
    public void ARetirementWithNoNetGainIsNeitherHeldNorUndecided()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", true, Row(Side.Before, "a", true), Row(Side.Before, "b", false), Row(Side.After, "a", true), Row(Side.After, "c", false)),
            new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.False(evidence.HoldIdentityUnavailable);
    }

    [Fact]
    public void ARetirementWithAGainAndOneUnsignedReadingIsUndecidedAndNotHeld()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", true, Row(Side.Before, "a", true), Row(Side.Before, "b", false),
            Row(Side.After, "a", true), Row(Side.After, "c", false), Row(Side.After, "x", false, exact: false)), new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.True(evidence.HoldIdentityUnavailable);
    }

    [Fact]
    public void ARetirementWithAnUnsignedReadingOnTheBeforeSideIsUndecidedAndNotHeld()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", true, Row(Side.Before, "a", true), Row(Side.Before, "x", false, exact: false),
            Row(Side.After, "a", true), Row(Side.After, "c", false), Row(Side.After, "d", false)), new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.True(evidence.HoldIdentityUnavailable);
    }
}
