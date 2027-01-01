using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;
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
    public void DepthStopsBeyondTheListedWordsAreStillKnown()
    {
        var evidence = new TrialGateEvidence();
        var words = Enumerable.Range(0, 30).Select(number => "w" + number.ToString("D2")).ToArray();
        foreach (var (word, number) in words.Select((word, number) => (word, number)))
        {
            evidence.Add(Case(word, false) with
            {
                After = ReviewCaseSideFacts.NotMeasured with
                {
                    Completion = Completion.Stopped, Parsed = false,
                    StopReasons = [number < 25 ? "time-limit" : "compound-depth"],
                },
            }, null);
        }

        Assert.Equal(words.Skip(25), evidence.DepthStoppedWords.Order(StringComparer.Ordinal));
        Assert.True(evidence.HasBudgetStop);
        Assert.DoesNotContain(evidence.StoppedWords, row => row.Reasons.Contains("compound-depth"));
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
    [InlineData(null, false)]
    public void AnUnapprovedWordThatDoublesIsHeldOnlyWhenItIsInAGoldSet(string? role, bool held) =>
        Assert.Equal(held ? ["w"] : [], Held(Case("w", false, role,
            Row(Side.Before, "a", false), Row(Side.After, "a", false), Row(Side.After, "b", false))));

    [Theory]
    [InlineData("reference", false, 1, 2)]
    [InlineData("reference", false, 2, 1)]
    [InlineData(null, false, 1, 2)]
    [InlineData(null, true, 1, 2)]
    [InlineData(null, true, 2, 1)]
    public void CopiesOfAReadingCountOnce(string? role, bool approved, int before, int after)
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", approved, role, [.. Enumerable.Repeat(Row(Side.Before, "a", approved), before),
            .. Enumerable.Repeat(Row(Side.After, "a", approved), after)]), new HashSet<string> { "set" });

        Assert.Empty(evidence.HeldWords);
        Assert.Empty(evidence.DoubledWords);
        Assert.Empty(evidence.LostCauses([]).Causes);
        Assert.False(evidence.HoldIdentityUnavailable);
    }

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
    public void AGoldWordWhoseEveryReadingIsReplacedByMoreIsHeldForTheLossAndForTheSecondReading()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("w", false, "reference", Row(Side.Before, "a", false), Row(Side.After, "b", false), Row(Side.After, "c", false)),
            new HashSet<string> { "set" });
        Assert.Equal(["w"], evidence.HeldWords);
        Assert.False(evidence.HoldIdentityUnavailable);
        Assert.Empty(evidence.HoldUndecidedWords);
    }

    // A V->N derivation replaces the Baseline reading, all signed.
    [Fact]
    public void ADerivationThatReplacesTheOnlyBaselineReadingIsHeldAndNotUnidentified()
    {
        static ReadingRow Derived(Side side, string digest) =>
            new(digest, side, IdentityState.Exact, [new Morph(Ids("stem"), Ids("msa"), [], "", ""), new Morph(Ids("nag"), Ids("derivational-msa"), [], "", ""),
                new Morph(Ids(digest), Ids("infl-msa"), [Ids(digest)], "", "")], true, [], []);
        var evidence = new TrialGateEvidence();
        evidence.Add(Case("Fylkajođiheaddji", false, "regression", Row(Side.Before, "old", false),
            Derived(Side.After, "n1"), Derived(Side.After, "n2"), Derived(Side.After, "n3")), new HashSet<string> { "set" });
        Assert.Equal(["Fylkajođiheaddji"], evidence.HeldWords);
        Assert.False(evidence.HoldIdentityUnavailable);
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
        Assert.Empty(evidence.LostCauses([]).Held);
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
        Assert.Equal(holds ? [] : [$"w\t{reason}; {WordTrialVerdict.NoParseBefore}"], evidence.ExpectedCappedWords);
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

    [Fact]
    public void DepthStopOnlyOnBeforeSideIsNotClassifiedAsDepthStopped()
    {
        var evidence = new TrialGateEvidence();
        evidence.Add(new ReviewCaseDelta("case-depth-before", "depth-before", "depth-before", "ws", false, false, false, [], [],
            [new ReviewMembership("gold", "case-depth-before", "regression", 1, null, null, [])], [])
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = true, StopReasons = [ParseEnding.Depth] },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, StopReasons = [ParseEnding.Work] },
        }, new HashSet<string> { "gold" });

        Assert.DoesNotContain("depth-before", evidence.DepthStoppedWords);
        Assert.Contains("depth-before", evidence.BlockingStoppedWords);
        var report = new ReportView("motif.proposal-review-report", 1, "r1", "d1", DetailLevel.Summary,
            new ReportPins("p", "prop", null, "intent", null, [], "j",
                new SIL.Motif.Contract.Baselines.BaselineToken("p", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                new CandidatePin("c", null, null), null, [], 0, null, null, new WarningCheckPins(null, null), [], "m", "review-v12"),
            new Freshness(FreshnessRelation.Current, []),
            new ReviewSummary("notice", [],
                new IncompleteSummary("Incomplete", 1, 1, new IncompleteSide(0, 1, []), new IncompleteSide(0, 1, []), [], 0),
                new WordformSummary(1, new Coverage(1, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(1, 0, 0, 0, null, CoveragePrecision.Exact, []), 0, 0),
                new ApprovedSummary(0, 0, 0, 0, 0),
                new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
                new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
                [], new NegativeSummary(0, 0, 0, 0), new ParserWorkChange(),
                new WarningSummary(0, 0, 0), [], new EffectsSummary(null, false), []),
            [.. Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0))],
            [], DetailAvailability.Available, [], null, null, null, [])
        {
            StoppedWords = evidence.StoppedWords,
            StoppedWordsTotal = evidence.StoppedTotal,
        };
        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(report), [],
            new TrialGateEvaluation.GateWords([], evidence.BlockingStoppedWords)
            {
                DepthStoppedWords = evidence.DepthStoppedWords,
                HasBudgetStop = evidence.HasBudgetStop,
            });
        var hold = Assert.Single(gate.Holds!, h => h.Kind == TrialHoldKind.StoppedWords);
        Assert.Contains("larger limit", hold.Remedy, StringComparison.Ordinal);
        Assert.DoesNotContain(ParseEnding.DepthWayOutPrefix, hold.Remedy, StringComparison.Ordinal);
    }

    private static string Canonical(int value) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(
        new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    // A stem and one affix; the sense ids of the affix are what a widened sense changes.
    private static ReadingRow Affixed(Side side, int affix, int[]? senses = null, bool approved = false)
    {
        var listed = senses ?? [affix];
        var signature = new ReadingSignature([
            new ReadingMorpheme(Canonical(1), Canonical(2), [], ReadingSenseStatus.Resolved, Canonical(3), Canonical(4), null, true,
                null, []),
            new ReadingMorpheme(Canonical(affix), listed.Length == 1 ? Canonical(listed[0]) : null,
                listed.Length == 1 ? [] : [.. listed.Select(Canonical)],
                listed.Length == 1 ? ReadingSenseStatus.Resolved : ReadingSenseStatus.Ambiguous, Canonical(affix + 100),
                Canonical(affix + 200), null, false, null, []),
        ]);
        return new(signature.Id, side, IdentityState.Exact,
            signature.Morphemes.Select(m => new Morph(m.AllomorphId, m.MsaId, [], "", "")).ToArray(), true,
            approved ? [Approval] : [], []) { Signature = signature };
    }

    private static TrialGateEvidence Gathered(params ReviewCaseDelta[] items)
    {
        var evidence = new TrialGateEvidence();
        foreach (var item in items) evidence.Add(item, new HashSet<string> { "set" });
        return evidence;
    }

    [Fact]
    public void WordsThatLoseTheSameAllomorphAreOneCauseAndSayHowManyLostAnApprovedReading()
    {
        var lost = Gathered(
            Case("a", true, Affixed(Side.Before, 10, approved: true), Affixed(Side.Before, 20), Affixed(Side.After, 20)),
            Case("b", false, "reference", Affixed(Side.Before, 10), Affixed(Side.Before, 20), Affixed(Side.After, 30)))
            .LostCauses([]);

        var shared = lost.Causes[0];
        Assert.Equal(("@allomorph:" + Canonical(210), 2L, 1L), (shared.Cause, shared.WordCount, shared.ApprovedWordCount));
        Assert.Equal(["a", "b"], lost.Held);
    }

    [Fact]
    public void DeclaringTheLostReadingLeavesTheSecondReadingHeld()
    {
        var evidence = Gathered(Case("a", false, "reference",
            Affixed(Side.Before, 10), Affixed(Side.After, 20), Affixed(Side.After, 30)));

        Assert.Empty(evidence.LostCauses([("a", "meant")]).Held);
        Assert.Equal(["a"], evidence.HeldWords);
    }

    [Fact]
    public void ADeclaredCauseCoversOnlyTheReadingsThatContainIt()
    {
        var lost = Gathered(Case("a", false, "reference",
                Affixed(Side.Before, 10), Affixed(Side.Before, 20), Affixed(Side.Before, 30), Affixed(Side.After, 30)))
            .LostCauses([("@entry:" + Canonical(10), "meant")]);

        Assert.Equal(["a"], lost.Held);
        Assert.Empty(lost.Covered);
        Assert.Equal(["meant", null], lost.Causes.Select(group => group.Reason));
    }

    [Fact]
    public void AWordLineCoversThatWordAloneAndALineThatMatchesNothingIsNamed()
    {
        var lost = Gathered(
            Case("a", false, "reference", Affixed(Side.Before, 10), Affixed(Side.Before, 20), Affixed(Side.After, 20)),
            Case("b", false, "reference", Affixed(Side.Before, 10), Affixed(Side.Before, 20), Affixed(Side.After, 20)))
            .LostCauses([("a", "meant"), ("nowhere", "meant"), ("@msa:" + Canonical(999), "meant")]);

        Assert.Equal(["a"], lost.Covered);
        Assert.Equal(["b"], lost.Held);
        Assert.Equal(["@msa:" + Canonical(999), "nowhere"], lost.Unmatched);
        var declared = Assert.Single(lost.Declared);
        Assert.Equal((2, 1), (declared.OldReadings.Count, declared.NewReadings.Count));
    }

    [Fact]
    public void AReadingCarriedIntoAWidenedSenseIsNotLost()
    {
        var lost = Gathered(Case("a", false, "reference", Affixed(Side.Before, 10), Affixed(Side.After, 10, [10, 11])))
            .LostCauses([]);

        Assert.Empty(lost.Causes);
    }

    [Fact]
    public void ASecondSenseOnAnApprovedStemIsKeptAndNotHeldOrLost()
    {
        var evidence = Gathered(Case("a", true, "reference",
            Affixed(Side.Before, 10, approved: true),
            Affixed(Side.After, 10, [10, 11], approved: true)));

        Assert.Empty(evidence.HeldWords);
        Assert.Empty(evidence.DoubledWords);
        Assert.Empty(evidence.LostCauses([]).Causes);
        Assert.False(evidence.HoldIdentityUnavailable);
    }

    [Fact]
    public void ASecondSensePlusANewStemIsDoubledNotLostOrUnidentified()
    {
        var gold = Gathered(Case("gold-word", true, "reference",
            Affixed(Side.Before, 10, approved: true),
            Affixed(Side.After, 10, [10, 11], approved: true),
            Affixed(Side.After, 20)));

        Assert.Equal(["gold-word"], gold.HeldWords);
        Assert.Empty(gold.LostCauses([]).Causes);
        Assert.False(gold.HoldIdentityUnavailable);

        var unapprovedGold = Gathered(Case("gold-unapproved", false, "reference",
            Affixed(Side.Before, 10),
            Affixed(Side.After, 10, [10, 11]),
            Affixed(Side.After, 20)));

        Assert.Equal(["gold-unapproved"], unapprovedGold.HeldWords);
        Assert.Empty(unapprovedGold.LostCauses([]).Causes);
        Assert.False(unapprovedGold.HoldIdentityUnavailable);

        var corpus = Gathered(Case("corpus-word", false, role: null,
            Affixed(Side.Before, 10),
            Affixed(Side.After, 10, [10, 11]),
            Affixed(Side.After, 20)));

        Assert.Empty(corpus.HeldWords);
        Assert.Equal(["corpus-word"], corpus.DoubledWords);
        Assert.Empty(corpus.LostCauses([]).Causes);
        Assert.False(corpus.HoldIdentityUnavailable);
    }

    [Fact]
    public void AReplacedSenseThatDropsTheOldSenseIsStillReportedAsLost()
    {
        var lost = Gathered(Case("a", false, "reference",
            Affixed(Side.Before, 10),
            Affixed(Side.After, 10, [11])))
            .LostCauses([]);

        Assert.Equal(["a"], lost.Held);
    }
}
