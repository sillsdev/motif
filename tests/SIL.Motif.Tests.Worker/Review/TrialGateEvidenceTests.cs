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
    public void ManyStoppedCasesKeepAnExactCountAndOnlyTheFirstInCaseKeyOrder()
    {
        var evidence = new TrialGateEvidence();
        const int stopped = 5_000;
        foreach (var number in Enumerable.Range(0, stopped).OrderBy(number => number * 7919 % stopped))
        {
            var word = "w" + number.ToString("D5");
            evidence.Add(Case(word, false) with
            {
                After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["time-limit"] },
            }, null);
        }
        Assert.Equal(stopped, evidence.StoppedTotal);
        Assert.Equal(ReportView.StoppedWordsShown, evidence.StoppedWords.Count);
        Assert.Equal(Enumerable.Range(0, ReportView.StoppedWordsShown).Select(number => "case-w" + number.ToString("D5")),
            evidence.StoppedWords.Select(item => item.CaseKey));
    }

    [Fact]
    public void StoppedWordInBothCorpusAndGateSetIsCountedAndListedOncePerSide()
    {
        var evidence = new TrialGateEvidence();
        var corpus = Case("saat", false) with
        {
            CaseKey = "sha256:ff518129",
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Unavailable, Parsed = null, StopReasons = ["invalid-evidence"] },
        };
        var gold = Case("saat", false, "reference") with
        {
            CaseKey = "sha256:0d77ebd8",
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Unavailable, Parsed = null, StopReasons = ["invalid-evidence"] },
        };
        var otherSide = Case("saat", false) with
        {
            CaseKey = "sha256:ff518129",
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["time-limit"] },
        };
        evidence.Add(corpus, null);
        evidence.Add(gold, new HashSet<string> { "set" });
        evidence.Add(otherSide, null);

        Assert.Equal(2, evidence.StoppedTotal);
        Assert.Equal(2, evidence.StoppedWords.Count);
        var before = Assert.Single(evidence.StoppedWords, item => item.Side == Side.Before);
        Assert.Equal("sha256:0d77ebd8", before.CaseKey);
        Assert.Equal("saat", before.Word);
        var after = Assert.Single(evidence.StoppedWords, item => item.Side == Side.After);
        Assert.Equal("saat", after.Word);
    }

    [Fact]
    public void StoppedWordInTwoWritingSystemsOnSameSideKeepsBoth()
    {
        var evidence = new TrialGateEvidence();
        var ws1 = Case("saat", false) with
        {
            CaseKey = "sha256:01",
            WritingSystemId = "ws1",
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["time-limit"] },
        };
        var ws2 = Case("saat", false) with
        {
            CaseKey = "sha256:02",
            WritingSystemId = "ws2",
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["memory-limit"] },
        };
        var ws1Dup = ws1 with { CaseKey = "sha256:03" };
        evidence.Add(ws1, null);
        evidence.Add(ws2, null);
        evidence.Add(ws1Dup, null);

        Assert.Equal(2, evidence.StoppedTotal);
        Assert.Equal(["sha256:01", "sha256:02"], evidence.StoppedWords.Select(item => item.CaseKey));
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
    public void AGoldWordWhoseAfterSideRepeatsAnIdenticalReadingIsHeld() =>
        Assert.Equal(["w"], Held(Case("w", false, "reference",
            Row(Side.Before, "a", false), Row(Side.After, "a", false), Row(Side.After, "a", false))));

    [Fact]
    public void AGoldWordWhoseBothSidesRepeatTheSameReadingTheSameTimesIsNotHeld() =>
        Assert.Empty(Held(Case("w", false, "reference",
            Row(Side.Before, "a", false), Row(Side.Before, "a", false), Row(Side.After, "a", false), Row(Side.After, "a", false))));

    [Fact]
    public void AnApprovedReadingThatAppearsTwiceAfterIsAnExtraReadingAndTheWordIsHeld() =>
        Assert.Equal(["w"], Held(Case("w", true,
            Row(Side.Before, "a", true), Row(Side.After, "a", true), Row(Side.After, "a", true))));

    [Fact]
    public void AnApprovedReadingDoubledBeforeAndAfterIsNotHeld() =>
        Assert.Empty(Held(Case("w", true,
            Row(Side.Before, "a", true), Row(Side.Before, "a", true), Row(Side.After, "a", true), Row(Side.After, "a", true))));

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
    public void AGoldWordWhoseEveryReadingIsReplacedIsNotHeldNorUnidentifiedButNamedAsReplaced()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false, "reference", Row(Side.Before, "a", false), Row(Side.After, "b", false), Row(Side.After, "c", false)),
            new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.False(evidence.HoldIdentityUnavailable);
        Assert.Empty(evidence.HoldUndecidedWords);
        Assert.Equal(["w"], evidence.BaselineReplacedWords);
    }

    // A V->N derivation replaces the Baseline reading, all signed.
    [Fact]
    public void ADerivationThatReplacesTheOnlyBaselineReadingNamesTheWordAndIsNotUnidentified()
    {
        static ReadingRow Derived(Side side, string digest) =>
            new(digest, side, IdentityState.Exact, [new Morph(Ids("stem"), Ids("msa"), [], "", ""), new Morph(Ids("nag"), Ids("derivational-msa"), [], "", ""),
                new Morph(Ids(digest), Ids("infl-msa"), [Ids(digest)], "", "")], true, [], []);
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("Fylkajođiheaddji", false, "regression", Row(Side.Before, "old", false),
            Derived(Side.After, "n1"), Derived(Side.After, "n2"), Derived(Side.After, "n3")), new HashSet<string> { "set" });
        Assert.Empty(evidence.HeldWords);
        Assert.False(evidence.HoldIdentityUnavailable);
        Assert.Equal(["Fylkajođiheaddji"], evidence.BaselineReplacedWords);
    }

    [Fact]
    public void AGoldWordWhoseOldReadingOnlyGainsAFeatureValueAlongsideANewReadingIsHeldNotReplaced()
    {
        static string Id(int value) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(
            new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        static ReadingRow Signed(Side side, ReadingSignature signature) =>
            new(signature.Id, side, IdentityState.Exact,
                signature.Morphemes.Select(m => new Morph(m.AllomorphId, m.MsaId, [], "", "")).ToArray(),
                true, [], []) { Signature = signature };

        var feat1 = new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(8)]);
        var feat2 = new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(8), Id(9)]);
        var oldSig = new ReadingSignature([
            new ReadingMorpheme(Id(1), Id(10), [], ReadingSenseStatus.Resolved, Id(11), Id(12), null, true, null, []),
            new ReadingMorpheme(Id(2), Id(20), [], ReadingSenseStatus.Resolved, Id(21), Id(22), null, false, null, [feat1]),
        ]);
        var updatedSig = new ReadingSignature([
            new ReadingMorpheme(Id(1), Id(10), [], ReadingSenseStatus.Resolved, Id(11), Id(12), null, true, null, []),
            new ReadingMorpheme(Id(2), Id(20), [], ReadingSenseStatus.Resolved, Id(21), Id(22), null, false, null, [feat2]),
        ]);
        var converbSig = new ReadingSignature([
            new ReadingMorpheme(Id(3), Id(30), [], ReadingSenseStatus.Resolved, Id(31), Id(32), null, true, null, []),
        ]);

        var evidence = new TrialGateEvidence();
        evidence.Add(Case("gold-feat", false, "reference",
            Signed(Side.Before, oldSig),
            Signed(Side.After, updatedSig),
            Signed(Side.After, converbSig)),
            new HashSet<string> { "set" });

        Assert.Equal(["gold-feat"], evidence.HeldWords);
        Assert.Empty(evidence.BaselineReplacedWords);
        Assert.False(evidence.HoldIdentityUnavailable);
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

    [Fact]
    public void AnOutsideWordWithAnUnsignedBaselineReadingAndAGainIsUndecided()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("outside", false,
            Row(Side.Before, "x", false, exact: false),
            Row(Side.After, "x", false, exact: false), Row(Side.After, "b", false)),
            new HashSet<string>());
        Assert.Empty(evidence.DoubledWords);
        Assert.True(evidence.HoldIdentityUnavailable);
        Assert.Equal(["outside"], evidence.HoldUndecidedWords);
    }

    [Fact]
    public void AnOutsideWordWithAnUnchangedUnsignedReadingIsNeitherDoubledNorUndecided()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("outside", false,
            Row(Side.Before, "x", false, exact: false),
            Row(Side.After, "x", false, exact: false)),
            new HashSet<string>());
        Assert.Empty(evidence.DoubledWords);
        Assert.False(evidence.HoldIdentityUnavailable);
    }

    [Fact]
    public void AnOutsideWordWhoseReadingIsReplacedBySeveralIsDoubled()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("gutma", false,
            Row(Side.Before, "old", false),
            Row(Side.After, "new1", false), Row(Side.After, "new2", false), Row(Side.After, "new3", false)),
            new HashSet<string>());
        Assert.Equal(["gutma"], evidence.DoubledWords);
        Assert.False(evidence.HoldIdentityUnavailable);
    }

    [Theory]
    [InlineData("work-limit")]
    [InlineData("memory-limit")]
    [InlineData("time-limit")]
    public void AnUnparsedWordThatFinishedBeforeAndStopsAfterHolds(string reason)
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false) with
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = false },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = null, StopReasons = [reason] },
        }, null);
        Assert.Equal(["w"], evidence.BlockingStoppedWords);
    }

    [Fact]
    public void AnUnparsedWordThatFinishedBeforeAndIsUnavailableWithoutAnAnswerAfterHolds()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false) with
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = false },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Unavailable, Parsed = null, StopReasons = ["invalid-evidence"] },
        }, null);
        Assert.Equal(["w"], evidence.BlockingStoppedWords);
    }

    [Theory]
    [InlineData(Completion.Unavailable)]
    [InlineData(Completion.Stopped)]
    public void AnUnparsedWordThatFinishedBeforeAndIsInventoryRejectedAfterDoesNotHoldAsStopped(Completion completion)
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false) with
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = false },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = completion, Parsed = false, StopReasons = ["invalid-evidence"] },
        }, null);
        Assert.Empty(evidence.BlockingStoppedWords);
    }

    [Fact]
    public void AWordStoppedOnBothSidesDoesNotHoldAsBlockingStopped()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false) with
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = null, StopReasons = ["work-limit"] },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = null, StopReasons = ["work-limit"] },
        }, null);
        Assert.Empty(evidence.BlockingStoppedWords);
    }

    [Theory]
    [InlineData("work-limit", false)]
    [InlineData("memory-limit", false)]
    [InlineData("time-limit", true)]
    public void ExpectCappedWaivesBudgetStopsOnUnparsedBeforeWordsButNotTimeouts(string reason, bool holds)
    {
        var evidence = new TrialGateEvidence(declaredCapped: ["w"]);
        evidence.Add(Case("w", false) with
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = false },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = null, StopReasons = [reason] },
        }, null);
        Assert.Equal(holds ? ["w"] : [], evidence.BlockingStoppedWords);
        Assert.Equal(holds ? [] : [$"w\t{reason}; {TrialGateEvidence.NoParseBefore}"], evidence.ExpectedCappedWords);
    }

    [Fact]
    public void ANegativeOnlyWordRejectedAfterIsNeitherALossNorBlockingStopped()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(new ReviewCaseDelta("case-neg", "neg", "neg", "ws", false, false, false, [], [],
            [new ReviewMembership("never", "case-neg", "negative", 1, null, null, [])], [])
        {
            NewlyRejectedNegative = true,
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = true },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Unavailable, Parsed = false },
        }, new HashSet<string> { "never" });
        Assert.Empty(evidence.Losses.Words);
        Assert.Empty(evidence.BlockingStoppedWords);
    }

    [Fact]
    public void AConflictingNegativeWordThatStopsParsingStaysALoss()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(new ReviewCaseDelta("case-both", "both", "both", "ws", true, false, false, [], [ReviewFlagId.NewWordFailures],
            [new ReviewMembership("never", "case-both", "negative", 1, null, null, []),
                new ReviewMembership("gold", "case-both", "regression", 1, null, null, [])],
            ["negative-positive-conflict"])
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = true },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = false },
        }, new HashSet<string> { "never", "gold" });
        Assert.Equal(["both"], evidence.Losses.Words);
    }
}
