using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class WordComparisonEngineTests
{
    private static string Id(int a, short b = 0, short c = 0) =>
        CanonicalId.FromGuid(new Guid(a, b, c, new byte[8])).Value;

    private static ReadingMorpheme Stem(
        int entry,
        int msa,
        int allomorph,
        string? senseId = null,
        IEnumerable<string>? candidates = null,
        ImmutableArray<ReadingFeatureValue>? features = null)
    {
        var cands = candidates is null ? ImmutableArray<string>.Empty : [.. candidates];
        var status = senseId is not null ? ReadingSenseStatus.Resolved
            : cands.Length > 1 ? ReadingSenseStatus.Ambiguous
            : ReadingSenseStatus.Unresolved;
        return new ReadingMorpheme(
            Id(entry, 1),
            senseId,
            cands,
            status,
            Id(msa, 2),
            Id(allomorph, 3),
            null,
            IsStem: true,
            Derivation: null,
            features ?? []);
    }

    private static ReadingMorpheme Affix(
        int entry,
        int msa,
        int allomorph,
        string? senseId = null,
        IEnumerable<string>? candidates = null,
        ImmutableArray<ReadingFeatureValue>? features = null)
    {
        var cands = candidates is null ? ImmutableArray<string>.Empty : [.. candidates];
        var status = senseId is not null ? ReadingSenseStatus.Resolved
            : cands.Length > 1 ? ReadingSenseStatus.Ambiguous
            : ReadingSenseStatus.Unresolved;
        return new ReadingMorpheme(
            Id(entry, 1),
            senseId,
            cands,
            status,
            Id(msa, 2),
            Id(allomorph, 3),
            null,
            IsStem: false,
            Derivation: null,
            features ?? []);
    }

    private static ReadingSignature Sig(params ReadingMorpheme[] morphemes) => new([.. morphemes]);

    private static ImmutableArray<ReadingFeatureValue> Feat(int feat, int val) =>
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(feat, 7)], [Id(val, 8)])];

    private static ReadingRow ExactRow(Side side, ReadingSignature sig, string? splitOf = null, params string[] expectations) =>
        new(sig.Id, side, IdentityState.Exact,
            [.. sig.Morphemes.Select(m => new Morph("f", m.MsaId!, [], m.EntryId ?? "", m.SenseId ?? "")
            {
                FormId = m.AllomorphId,
            })],
            true, expectations, [])
        {
            Signature = sig,
            SplitOfListedEntry = splitOf,
        };

    private static ReviewCaseDelta Case(IReadOnlyList<ReadingRow> readings,
        IReadOnlyList<ReviewMembership>? memberships = null,
        IReadOnlyList<ReviewAssertion>? assertions = null) =>
        new("c/1", "k/1", "word", "qaa", false, false, false, [],
            [], memberships ?? [], [])
        {
            Assertions = assertions ?? [],
            Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
            Readings = readings,
        };

    [Fact]
    public void ExactAndLargePathsBuildZeroReadingSignaturesAndMatchDeterministically()
    {
        var readings = Enumerable.Range(1, 12)
            .Select(i => Sig(Stem(i, i, i, senseId: Id(i, 4))))
            .ToArray();

        using var scope = ReadingSignature.TrackBuilds(out var built);
        var result = WordComparisonEngine.PairReadings(readings, readings.Reverse().ToArray());

        Assert.Equal(0, Volatile.Read(ref built.Value));
        Assert.Empty(result.Lost);
        Assert.Empty(result.Added);
        Assert.Equal(12, result.Pairs.Count);
        Assert.All(result.Pairs, p => Assert.Equal(ReadingPairKind.Exact, p.Kind));
    }

    [Fact]
    public void SenseReducedCoversAmbiguousCandidateNarrowingAndChangeWhileGuardingResolvedSenses()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4), s3 = Id(3, 4), s4 = Id(4, 4);

        // [s1, s2, s3] -> [s1, s2]
        var narrowed = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, candidates: [s1, s2, s3]))],
            [Sig(Stem(1, 1, 1, candidates: [s1, s2]))]);
        Assert.Empty(narrowed.Lost);
        Assert.Empty(narrowed.Added);
        Assert.Equal(ReadingPairKind.SenseReduced, Assert.Single(narrowed.Pairs).Kind);

        // [s1, s2] -> s1 (resolved)
        var resolved = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, candidates: [s1, s2]))],
            [Sig(Stem(1, 1, 1, senseId: s1))]);
        Assert.Empty(resolved.Lost);
        Assert.Equal(ReadingPairKind.SenseReduced, Assert.Single(resolved.Pairs).Kind);

        // [s1, s2] -> [s1, s3]
        var shifted = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, candidates: [s1, s2]))],
            [Sig(Stem(1, 1, 1, candidates: [s1, s3]))]);
        Assert.Empty(shifted.Lost);
        Assert.Equal(ReadingPairKind.SenseReduced, Assert.Single(shifted.Pairs).Kind);

        // [s1, s2] -> unresolved
        var dropped = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, candidates: [s1, s2]))],
            [Sig(Stem(1, 1, 1))]);
        Assert.Empty(dropped.Lost);
        Assert.Equal(ReadingPairKind.SenseReduced, Assert.Single(dropped.Pairs).Kind);

        // Resolved SenseId != null MUST be protected: losing s1 -> s2, unresolved, or [s2, s3] is genuinely lost.
        foreach (var badAfter in new[]
        {
            Sig(Stem(1, 1, 1, senseId: s2)),
            Sig(Stem(1, 1, 1)),
            Sig(Stem(1, 1, 1, candidates: [s2, s3])),
        })
        {
            var lost = WordComparisonEngine.PairReadings([Sig(Stem(1, 1, 1, senseId: s1))], [badAfter]);
            Assert.Single(lost.Lost);
            Assert.Single(lost.Added);
            Assert.Empty(lost.Pairs);
        }

        // Multi-morpheme: resolved affix kept, ambiguous stem narrowed -> SenseReduced.
        var multiOk = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, candidates: [s1, s2, s3]), Affix(9, 9, 9, senseId: s4))],
            [Sig(Stem(1, 1, 1, candidates: [s1, s2]), Affix(9, 9, 9, senseId: s4))]);
        Assert.Empty(multiOk.Lost);
        Assert.Equal(ReadingPairKind.SenseReduced, Assert.Single(multiOk.Pairs).Kind);

        // Multi-morpheme: resolved affix LOST even though stem narrowed -> LOST.
        var multiLost = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, candidates: [s1, s2, s3]), Affix(9, 9, 9, senseId: s4))],
            [Sig(Stem(1, 1, 1, candidates: [s1, s2]), Affix(9, 9, 9, senseId: s3))]);
        Assert.Single(multiLost.Lost);
    }

    [Fact]
    public void AllomorphChangeRespectsScopePurityAndResolvedSenseGuard()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4);
        var beforeAffix = Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 100));
        var afterAffix = Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 101));

        // Default affix-only scope: affix allomorph swap pairs as AllomorphChange.
        var affixSwap = WordComparisonEngine.PairReadings([beforeAffix], [afterAffix]);
        Assert.Empty(affixSwap.Lost);
        Assert.Empty(affixSwap.Added);
        Assert.Equal(ReadingPairKind.AllomorphChange, Assert.Single(affixSwap.Pairs).Kind);

        // Default affix-only scope: stem allomorph swap stays lost and added.
        var beforeStem = Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 100));
        var afterStem = Sig(Stem(1, 1, 2, senseId: s1), Affix(10, 10, 100));
        var stemDefault = WordComparisonEngine.PairReadings([beforeStem], [afterStem], allomorphScope: AllomorphMatchScope.AffixOnly);
        Assert.Single(stemDefault.Lost);
        Assert.Single(stemDefault.Added);
        Assert.Empty(stemDefault.Pairs);

        // Under AnyMorpheme, stem allomorph swap pairs as AllomorphChange.
        var stemAny = WordComparisonEngine.PairReadings([beforeStem], [afterStem], allomorphScope: AllomorphMatchScope.AnyMorpheme);
        Assert.Empty(stemAny.Lost);
        Assert.Empty(stemAny.Added);
        Assert.Equal(ReadingPairKind.AllomorphChange, Assert.Single(stemAny.Pairs).Kind);

        // Affix allomorph swap that also loses a resolved sense MUST be lost.
        var lostSense = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 100))],
            [Sig(Stem(1, 1, 1, senseId: s2), Affix(10, 10, 101))]);
        Assert.Single(lostSense.Lost);

        // Affix allomorph swap that also changes a feature MUST NOT hide inside AllomorphChange.
        var changedFeat = WordComparisonEngine.PairReadings(
            [Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 100, features: Feat(1, 1)))],
            [Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 101, features: Feat(1, 2)))]);
        Assert.Single(changedFeat.Lost);
    }

    [Fact]
    public void OneToTwoAllomorphCountIncreaseRemainsAddedAndTriggersHold()
    {
        var a = Sig(Stem(1, 1, 1), Affix(10, 10, 100));
        var b = Sig(Stem(1, 1, 1), Affix(10, 10, 101));
        var c = Sig(Stem(1, 1, 1), Affix(10, 10, 102));

        // A -> A + B: Exact(A, A), Added=[B].
        var increased = WordComparisonEngine.PairReadings([a], [a, b]);
        Assert.Empty(increased.Lost);
        Assert.Equal([b], increased.Added);
        Assert.Equal(ReadingPairKind.Exact, Assert.Single(increased.Pairs).Kind);

        var comparedIncrease = WordComparisonEngine.CompareCase(new WordComparisonInput(
            Case([ExactRow(Side.Before, a), ExactRow(Side.After, a), ExactRow(Side.After, b)]),
            new WordRules(EntryMergeMap.Empty, null, new HashSet<string>())));
        Assert.Equal(SecondReading.Doubled, comparedIncrease.Verdict.SecondReading);

        // A -> B + C: 1 AllomorphChange pair, Added=[1] (still triggers Doubled!).
        var replacedPlusExtra = WordComparisonEngine.PairReadings([a], [b, c]);
        Assert.Empty(replacedPlusExtra.Lost);
        Assert.Single(replacedPlusExtra.Added);
        Assert.Equal(ReadingPairKind.AllomorphChange, Assert.Single(replacedPlusExtra.Pairs).Kind);
        var comparedExtra = WordComparisonEngine.CompareCase(new WordComparisonInput(
            Case([ExactRow(Side.Before, a), ExactRow(Side.After, b), ExactRow(Side.After, c)]),
            new WordRules(EntryMergeMap.Empty, null, new HashSet<string>())));
        Assert.Equal(SecondReading.Doubled, comparedExtra.Verdict.SecondReading);
    }

    [Fact]
    public void PrecedenceIsGloballyStrictRegardlessOfInputOrder()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4), s3 = Id(3, 4), s4 = Id(4, 4);
        var beforeA = Sig(Stem(1, 1, 1, candidates: [s1, s2]), Affix(10, 10, 100));
        var beforeB = Sig(Stem(1, 1, 1, candidates: [s1, s4]), Affix(10, 10, 100));
        var widenedA = Sig(Stem(1, 1, 1, candidates: [s1, s2, s3]), Affix(10, 10, 100));
        var allomorphB = Sig(Stem(1, 1, 1, candidates: [s1, s4]), Affix(10, 10, 101));

        // Even reversed, beforeA pairs as SenseWidened and beforeB pairs as AllomorphChange.
        var result = WordComparisonEngine.PairReadings([beforeB, beforeA], [allomorphB, widenedA]);
        Assert.Empty(result.Lost);
        Assert.Empty(result.Added);
        Assert.Contains(result.Pairs, p => p.Before == beforeA && p.After == widenedA && p.Kind == ReadingPairKind.SenseWidened);
        Assert.Contains(result.Pairs, p => p.Before == beforeB && p.After == allomorphB && p.Kind == ReadingPairKind.AllomorphChange);
    }

    [Fact]
    public void AllAddedSplitMatchesTrialChangeCounterWhenExistingReadingWidens()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4);
        var before = Sig(Stem(1, 1, 1, senseId: s1));
        var widened = Sig(Stem(1, 1, 1, candidates: [s1, s2]));
        var splitExtra = Sig(Stem(2, 2, 2, senseId: s2));

        var item = Case([
            ExactRow(Side.Before, before),
            ExactRow(Side.After, widened),
            ExactRow(Side.After, splitExtra, splitOf: Id(99, 1)),
        ]);
        var afterAnalyses = new[]
        {
            new ParseAnalysis([]) { Signature = widened },
            new ParseAnalysis([]) { Signature = splitExtra, SplitOfListedEntry = Id(99, 1) },
        };
        var compared = WordComparisonEngine.CompareCase(new WordComparisonInput(
            item,
            new WordRules(EntryMergeMap.Empty, null, new HashSet<string>()),
            RetiredBefore: [new ParseAnalysis([]) { Signature = before }],
            RetiredAfter: afterAnalyses));

        Assert.Equal(SecondReading.Doubled, compared.Verdict.SecondReading);
        Assert.Equal(TrialChangeKind.SecondReadingAdded, compared.ChangeKind);
    }

    [Fact]
    public void PartialLossTallyExcludesSenseReducedAndAllomorphChangeAndGroupsThemSeparately()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4), s3 = Id(3, 4);
        var tally = new PartialLossTally();
        tally.Add("affix-word",
            [Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 100))],
            [Sig(Stem(1, 1, 1, senseId: s1), Affix(10, 10, 101))]);
        tally.Add("sense-word",
            [Sig(Stem(2, 2, 2, candidates: [s1, s2, s3]))],
            [Sig(Stem(2, 2, 2, candidates: [s1, s2]))]);
        tally.Add("real-loss",
            [Sig(Stem(3, 3, 3, senseId: s1)), Sig(Stem(4, 4, 4, senseId: s2))],
            [Sig(Stem(3, 3, 3, senseId: s1))]);

        var summary = tally.Summary([]);
        Assert.Equal(1, summary.WordCount);
        Assert.Equal(1, summary.UndeclaredWordCount);
        Assert.Null(summary.FeatureOnly);

        var allomorph = Assert.Single(summary.AllomorphOnly!.Changes);
        Assert.Equal((Id(10, 1), Id(10, 2), Id(100, 3), Id(101, 3), 1L, "affix-word"),
            (allomorph.EntryId, allomorph.MsaId, allomorph.OldAllomorphId, allomorph.NewAllomorphId, allomorph.Count, allomorph.ExampleWord));

        var sense = Assert.Single(summary.SenseReduced!.Changes);
        Assert.Equal((Id(2, 1), Id(2, 2), 1L, "sense-word"), (sense.EntryId, sense.MsaId, sense.Count, sense.ExampleWord));
        Assert.Equal([s3], sense.RemovedSenseIds);
    }

    [Fact]
    public void FormatHoldsRendersInPrecedenceOrderAndReturnsNullWhenEmpty()
    {
        Assert.Null(WordComparisonEngine.FormatHolds([], [], [], new ParserWorkChange()));

        var text = WordComparisonEngine.FormatHolds(
            [
                TrialGateEvaluation.HeldHold(["a"]),
                TrialGateEvaluation.DoubledHold(["b"]),
                TrialGateEvaluation.SplitListedHold(["c"]),
                TrialGateEvaluation.UnidentifiedHold(["d"]),
            ],
            [],
            [],
            new ParserWorkChange());
        Assert.NotNull(text);
        Assert.True(text!.IndexOf("competing reading", StringComparison.Ordinal) <
            text.IndexOf("outside the approved words", StringComparison.Ordinal));
        Assert.True(text.IndexOf("outside the approved words", StringComparison.Ordinal) <
            text.IndexOf("splits a listed word", StringComparison.Ordinal));
        Assert.True(text.IndexOf("splits a listed word", StringComparison.Ordinal) <
            text.IndexOf("no exact identity", StringComparison.Ordinal));
    }

    [Fact]
    public void AffixAllomorphSwapWithNarrowedOrLostUnresolvedStemSensesRemainsLost()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4), s3 = Id(3, 4), s99 = Id(99, 4);
        var before = Sig(Stem(1, 1, 1, candidates: [s1, s2, s3]), Affix(10, 10, 100));
        var goldMembership = new[] { new ReviewMembership("gold", "gold", "regression", 1, null, null, []) };
        var rules = new WordRules(EntryMergeMap.Empty, new HashSet<string>(StringComparer.Ordinal) { "gold" }, new HashSet<string>());

        foreach (var after in new[]
        {
            Sig(Stem(1, 1, 1, candidates: [s1, s2]), Affix(10, 10, 101)),
            Sig(Stem(1, 1, 1), Affix(10, 10, 101)),
            Sig(Stem(1, 1, 1, senseId: s99), Affix(10, 10, 101)),
        })
        {
            var pairing = WordComparisonEngine.PairReadings([before], [after]);
            Assert.Single(pairing.Lost);
            Assert.Single(pairing.Added);
            Assert.Empty(pairing.Pairs);

            var compared = WordComparisonEngine.CompareCase(new WordComparisonInput(
                Case([ExactRow(Side.Before, before), ExactRow(Side.After, after)], goldMembership),
                rules,
                RetiredBefore: [new ParseAnalysis([]) { Signature = before }],
                RetiredAfter: [new ParseAnalysis([]) { Signature = after }]));
            Assert.Single(compared.Verdict.LostReadings);

            var tally = new PartialLossTally();
            tally.Add("combo", pairing);
            var summary = tally.Summary([]);
            Assert.Equal(1, summary.WordCount);
            Assert.Null(summary.AllomorphOnly);
            Assert.Null(summary.SenseReduced);
        }
    }

    [Fact]
    public void GoldWordWithNarrowedUnresolvedStemSensesHoldsViaLostReadings()
    {
        string s1 = Id(1, 4), s2 = Id(2, 4), s3 = Id(3, 4);
        var before = Sig(Stem(1, 1, 1, candidates: [s1, s2, s3]));
        var after = Sig(Stem(1, 1, 1, candidates: [s1, s2]));
        var goldMembership = new[] { new ReviewMembership("gold", "gold", "regression", 1, null, null, []) };
        var rules = new WordRules(EntryMergeMap.Empty, new HashSet<string>(StringComparer.Ordinal) { "gold" }, new HashSet<string>());

        var compared = WordComparisonEngine.CompareCase(new WordComparisonInput(
            Case([ExactRow(Side.Before, before), ExactRow(Side.After, after)], goldMembership),
            rules,
            RetiredBefore: [new ParseAnalysis([]) { Signature = before }],
            RetiredAfter: [new ParseAnalysis([]) { Signature = after }]));

        Assert.Single(compared.Verdict.LostReadings);
        Assert.True(compared.PartialPairing!.HasSenseReduced);
    }

    [Fact]
    public void EntryMergeMapRemapPairsMergedReadingAsMerge()
    {
        var merges = EntryMergeMap.From([new EntryMergeStep(
            Id(1, 1),
            Id(2, 1),
            new Dictionary<string, string> { [Id(1, 2)] = Id(2, 2) },
            new Dictionary<string, string> { [Id(1, 3)] = Id(2, 3) },
            new Dictionary<string, string> { [Id(1, 4)] = Id(2, 4) })]);
        var oldSig = Sig(Stem(1, 1, 1, senseId: Id(1, 4)));
        var mergedSig = Sig(Stem(2, 2, 2, senseId: Id(2, 4)));

        // Survivor added: old=[oldSig] -> [mergedSig].
        var added = WordComparisonEngine.PairReadings([oldSig], [mergedSig], merges);
        Assert.Empty(added.Lost);
        Assert.Empty(added.Added);
        Assert.Equal(ReadingPairKind.Merge, Assert.Single(added.Pairs).Kind);

        // Survivor already exact: old=[oldSig, mergedSig] -> [mergedSig].
        var existing = WordComparisonEngine.PairReadings([oldSig, mergedSig], [mergedSig], merges);
        Assert.Empty(existing.Lost);
        Assert.Empty(existing.Added);
        Assert.Contains(existing.Pairs, p => p.Before == mergedSig && p.Kind == ReadingPairKind.Exact);
        Assert.Contains(existing.Pairs, p => p.Before == oldSig && p.Kind == ReadingPairKind.Merge);
    }

    private static ReviewCaseDelta CircumfixCase(
        IReadOnlyList<ReadingRow>? readings,
        ReviewCaseSideFacts before,
        ReviewCaseSideFacts after) =>
        new("c/1", "k/1", "word", "qaa", false, false, false, [], [], [], [])
        {
            Before = before,
            After = after,
            Readings = readings,
        };

    private static ReviewCaseSideFacts UnavailableAnalysed(params string[] details) =>
        new(Completion.Unavailable, true, [], [], [], [])
        {
            Outcome = "analysed",
            StopDetails = details,
        };

    [Fact]
    public void UnchangedCircumfixProjectionFailureWithShiftedOrdinalsDoesNotBlock()
    {
        var reading = Sig(Stem(1, 1, 1, senseId: Id(1, 4)), Affix(10, 10, 100));
        var item = CircumfixCase(
            [ExactRow(Side.Before, reading), ExactRow(Side.After, reading)],
            UnavailableAnalysed("circumfix allomorph ordinal 12 is missing occurrence 1"),
            UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1"));

        var result = WordComparisonEngine.CompareCase(
            new WordComparisonInput(item, new WordRules(EntryMergeMap.Empty, null, new HashSet<string>())));

        Assert.True(result.UnchangedCircumfixProjectionFailure);
        Assert.False(result.Verdict.BlockingStop);
    }

    [Fact]
    public void UnchangedCircumfixProjectionFailureMatchesUnsignedMorphGuidsAndMultipleReorderedEntries()
    {
        var form = Id(10, 3);
        var msa = Id(10, 2);
        ReadingRow Unsigned(Side side) =>
            new(null, side, IdentityState.Unavailable, [new Morph(form, msa, [], "", "")], true, [], []);
        var item = CircumfixCase(
            [Unsigned(Side.Before), Unsigned(Side.After)],
            UnavailableAnalysed(
                "circumfix allomorph ordinal 12 is missing occurrence 1",
                "circumfix allomorph ordinal 19 is missing occurrence 2"),
            UnavailableAnalysed(
                "circumfix allomorph ordinal 17 is missing occurrence 2",
                "circumfix allomorph ordinal 10 is missing occurrence 1"));

        var result = WordComparisonEngine.CompareCase(
            new WordComparisonInput(item, new WordRules(EntryMergeMap.Empty, null, new HashSet<string>())));

        Assert.True(result.UnchangedCircumfixProjectionFailure);
        Assert.False(result.Verdict.BlockingStop);
    }

    [Fact]
    public void NewOrChangedCircumfixProjectionFailureStillBlocks()
    {
        var rules = new WordRules(EntryMergeMap.Empty, null, new HashSet<string>());
        var r1 = Sig(Stem(1, 1, 1, senseId: Id(1, 4)), Affix(10, 10, 100));
        var r2 = Sig(Stem(1, 1, 1, senseId: Id(1, 4)), Affix(10, 10, 101));
        var completeBefore = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []) { Outcome = "analysed" };
        var circBefore = UnavailableAnalysed("circumfix allomorph ordinal 12 is missing occurrence 1");

        ReviewCaseDelta[] blockingCases =
        [
            // New circumfix failure on after.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                completeBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1")),
            // Different occurrence index.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                circBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 2")),
            // Extra circumfix failure entry on after.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                circBefore, UnavailableAnalysed(
                    "circumfix allomorph ordinal 10 is missing occurrence 1",
                    "circumfix allomorph ordinal 11 is missing occurrence 1")),
            // Different resolved allomorph GUID despite matching failure pattern.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r2)],
                circBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1")),
            // Different outcome.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                circBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1") with { Outcome = "failed" }),
            // Missing outcome.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                circBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1") with { Outcome = null }),
            // Non-empty stop reason.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                circBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1") with { StopReasons = ["invalid-evidence"] }),
            // Real parse stop after circumfix baseline.
            CircumfixCase([ExactRow(Side.Before, r1)],
                circBefore, new ReviewCaseSideFacts(Completion.Stopped, null, ["work-limit"], [], [], []) { Outcome = "capped" }),
            // Non-circumfix unavailable detail, even identical on both sides.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                UnavailableAnalysed("Reading 0 lacks nonempty authoritative Form/MSA/InflType GUIDs."),
                UnavailableAnalysed("Reading 0 lacks nonempty authoritative Form/MSA/InflType GUIDs.")),
            // Mixed circumfix and non-circumfix details.
            CircumfixCase([ExactRow(Side.Before, r1), ExactRow(Side.After, r1)],
                UnavailableAnalysed("circumfix allomorph ordinal 12 is missing occurrence 1", "other projection failure"),
                UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1", "other projection failure")),
            // Readings not captured.
            CircumfixCase(null, circBefore, UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1")),
        ];

        foreach (var item in blockingCases)
        {
            var result = WordComparisonEngine.CompareCase(new WordComparisonInput(item, rules));
            Assert.False(result.UnchangedCircumfixProjectionFailure);
            Assert.True(result.Verdict.BlockingStop);
        }
    }

    [Fact]
    public void UnchangedCircumfixProjectionFailureViaLowercaseTwinReadingsDoesNotBlock()
    {
        var reading = Sig(Stem(1, 1, 1, senseId: Id(1, 4)), Affix(10, 10, 100));
        var item = CircumfixCase(
            null,
            UnavailableAnalysed("circumfix allomorph ordinal 12 is missing occurrence 1") with { Parsed = null },
            UnavailableAnalysed("circumfix allomorph ordinal 10 is missing occurrence 1") with { Parsed = null });

        var result = WordComparisonEngine.CompareCase(new WordComparisonInput(
            item,
            new WordRules(EntryMergeMap.Empty, null, new HashSet<string>()),
            LostSides: ([ExactRow(Side.Before, reading)], [ExactRow(Side.After, reading)])));

        Assert.True(result.UnchangedCircumfixProjectionFailure);
        Assert.False(result.Verdict.BlockingStop);
    }
}
