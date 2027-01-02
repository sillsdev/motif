using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>Which morphemes may swap <see cref="ReadingMorpheme.AllomorphId"/> without losing the reading.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<AllomorphMatchScope>))]
public enum AllomorphMatchScope
{
    /// <summary>Only affix morphemes may swap allomorphs; stem swaps stay distinct.</summary>
    [JsonStringEnumMemberName("affix-only")] AffixOnly,

    /// <summary>Any morpheme may swap allomorphs of the same entry and MSA.</summary>
    [JsonStringEnumMemberName("any-morpheme")] AnyMorpheme,
}

/// <summary>How a before reading paired with an after reading in <see cref="WordComparisonEngine.PairReadings"/>.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ReadingPairKind>))]
public enum ReadingPairKind
{
    /// <summary>Same canonical <see cref="ReadingSignature.Id"/>.</summary>
    [JsonStringEnumMemberName("exact")] Exact,

    /// <summary>Carried into a merged target reading by <see cref="EntryMergeMap"/>.</summary>
    [JsonStringEnumMemberName("merge")] Merge,

    /// <summary>Same identity, allomorph and features; all before senses kept, extras added.</summary>
    [JsonStringEnumMemberName("sense-widened")] SenseWidened,

    /// <summary>Same identity, allomorph and features; resolved senses kept, candidates narrowed.</summary>
    [JsonStringEnumMemberName("sense-reduced")] SenseReduced,

    /// <summary>Same identity, allomorph and kept senses; feature values differ.</summary>
    [JsonStringEnumMemberName("feature-only")] FeatureOnly,

    /// <summary>Same identity, features and resolved senses; allomorph changed within scope.</summary>
    [JsonStringEnumMemberName("allomorph-change")] AllomorphChange,
}

/// <summary>One deterministic 1-to-1 pair of readings across before and after.</summary>
public sealed record ReadingPair(ReadingSignature Before, ReadingSignature After, ReadingPairKind Kind);

/// <summary>The result of pairing before and after signed readings 1-to-1.</summary>
/// <param name="Pairs">Every paired reading with its classification.</param>
/// <param name="Lost">Before readings with no after counterpart.</param>
/// <param name="Added">After readings with no before counterpart.</param>
public sealed record ReadingPairingResult(
    IReadOnlyList<ReadingPair> Pairs,
    IReadOnlyList<ReadingSignature> Lost,
    IReadOnlyList<ReadingSignature> Added)
{
    /// <summary>True when at least one pair narrowed or changed unresolved sense candidates.</summary>
    public bool HasSenseReduced => HasKind(ReadingPairKind.SenseReduced);

    /// <summary>True when at least one pair swapped an allomorph within scope.</summary>
    public bool HasAllomorphChange => HasKind(ReadingPairKind.AllomorphChange);

    /// <summary>True when at least one pair changed only feature values.</summary>
    public bool HasFeatureOnly => HasKind(ReadingPairKind.FeatureOnly);

    private bool HasKind(ReadingPairKind kind)
    {
        for (var i = 0; i < Pairs.Count; i++)
            if (Pairs[i].Kind == kind) return true;
        return false;
    }
}

/// <summary>Inputs for judging one case through <see cref="WordComparisonEngine.CompareCase"/>.</summary>
public sealed record WordComparisonInput(
    ReviewCaseDelta Item,
    WordRules Rules,
    (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After)? LostSides = null,
    Func<ReadingPatternCover?>? Pattern = null,
    bool BeforeRejected = false,
    IReadOnlyList<ParseAnalysis>? RetiredBefore = null,
    IReadOnlyList<ParseAnalysis>? RetiredAfter = null,
    AllomorphMatchScope AllomorphScope = AllomorphMatchScope.AffixOnly);

/// <summary>Unified gate verdict, change classification, and partial-loss pairing for one judged case.</summary>
public sealed record WordComparisonResult(
    WordVerdict Verdict,
    TrialChangeKind? ChangeKind,
    TrialChangeKind? LossKind,
    ReadingPairingResult? PartialPairing,
    bool SenseReduced,
    bool AllomorphChanged)
{
    /// <summary>
    /// True when both sides stayed <c>analysed</c> with empty stop reasons, identical resolved readings, and the
    /// same circumfix projection-failure pattern modulo volatile allomorph ordinals.
    /// </summary>
    public bool UnchangedCircumfixProjectionFailure { get; init; }
}

/// <summary>
/// Pure comparison engine pairing before and after readings 1-to-1 in deterministic precedence order for both
/// Trials and <c>check</c>. Zero LibLCM, zero I/O, zero side effects.
/// </summary>
public static partial class WordComparisonEngine
{
    /// <summary>
    /// Pairs <paramref name="before"/> and <paramref name="after"/> signed readings 1-to-1 in deterministic precedence
    /// order: <see cref="ReadingPairKind.Exact"/>, <see cref="ReadingPairKind.Merge"/>,
    /// <see cref="ReadingPairKind.SenseWidened"/>, <see cref="ReadingPairKind.SenseReduced"/>,
    /// <see cref="ReadingPairKind.FeatureOnly"/>, <see cref="ReadingPairKind.AllomorphChange"/>.
    /// </summary>
    public static ReadingPairingResult PairReadings(
        IReadOnlyList<ReadingSignature> before,
        IReadOnlyList<ReadingSignature> after,
        EntryMergeMap? merges = null,
        AllomorphMatchScope allomorphScope = AllomorphMatchScope.AffixOnly)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var activeMerges = merges is { IsEmpty: false } ? merges : null;

        var pairs = new List<ReadingPair>();
        var lostCandidates = new List<ReadingSignature>();
        var added = new List<ReadingSignature>();

        if (before.Count <= 8 && after.Count <= 8)
        {
            for (var i = 0; i < after.Count; i++)
            {
                var sig = after[i];
                if (!ContainsId(before, sig.Id) && !ContainsListId(added, sig.Id))
                    added.Add(sig);
            }
            for (var i = 0; i < before.Count; i++)
            {
                var sig = before[i];
                if (ContainsListId(lostCandidates, sig.Id) || ContainsExactPair(pairs, sig.Id))
                    continue;
                var match = FindById(after, sig.Id);
                if (match is not null)
                    pairs.Add(new ReadingPair(sig, match, ReadingPairKind.Exact));
                else
                    lostCandidates.Add(sig);
            }
        }
        else
        {
            var beforeIds = new HashSet<string>(before.Count, StringComparer.Ordinal);
            for (var i = 0; i < before.Count; i++) beforeIds.Add(before[i].Id);
            var afterById = new Dictionary<string, ReadingSignature>(after.Count, StringComparer.Ordinal);
            for (var i = 0; i < after.Count; i++) afterById.TryAdd(after[i].Id, after[i]);

            var seenAdded = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < after.Count; i++)
            {
                var sig = after[i];
                if (!beforeIds.Contains(sig.Id) && seenAdded.Add(sig.Id))
                    added.Add(sig);
            }
            var seenBefore = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < before.Count; i++)
            {
                var sig = before[i];
                if (!seenBefore.Add(sig.Id)) continue;
                if (afterById.TryGetValue(sig.Id, out var match))
                    pairs.Add(new ReadingPair(sig, match, ReadingPairKind.Exact));
                else
                    lostCandidates.Add(sig);
            }
        }

        if (lostCandidates.Count == 0)
            return new ReadingPairingResult(pairs, [], added);

        if (lostCandidates.Count > 1)
            lostCandidates.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        if (added.Count > 1)
            added.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));

        // Pass 2: Merge remaps (a survivor may already be an exact match with another before reading).
        if (activeMerges is not null)
        {
            for (var i = 0; i < lostCandidates.Count;)
            {
                var lost = lostCandidates[i];
                var carried = activeMerges.Remap(lost);
                if (!ReferenceEquals(carried, lost))
                {
                    var addedAt = -1;
                    for (var j = 0; j < added.Count; j++)
                        if (ReadingDeltaBuilder.SensesKept(carried, added[j])) { addedAt = j; break; }
                    if (addedAt >= 0)
                    {
                        pairs.Add(new ReadingPair(lost, added[addedAt], ReadingPairKind.Merge));
                        added.RemoveAt(addedAt);
                        lostCandidates.RemoveAt(i);
                        continue;
                    }
                    ReadingSignature? existing = null;
                    for (var j = 0; j < after.Count; j++)
                        if (ReadingDeltaBuilder.SensesKept(carried, after[j])) { existing = after[j]; break; }
                    if (existing is not null)
                    {
                        pairs.Add(new ReadingPair(lost, existing, ReadingPairKind.Merge));
                        lostCandidates.RemoveAt(i);
                        continue;
                    }
                }
                i++;
            }
        }

        if (lostCandidates.Count == 0 || added.Count == 0)
            return new ReadingPairingResult(pairs, lostCandidates, added);

        // Pass 3: SenseWidened (same analysis, allomorph and features; every before sense preserved).
        PairPass(lostCandidates, added, pairs, ReadingPairKind.SenseWidened,
            (left, right) => SameMorphemes(left, right, checkFeatures: true, requireSameAllomorph: true, allomorphScope) &&
                ReadingDeltaBuilder.ListedSensesKept(left, right));

        // Pass 4: SenseReduced (resolved SenseId kept; unresolved candidates narrowed/changed).
        PairPass(lostCandidates, added, pairs, ReadingPairKind.SenseReduced,
            (left, right) => SameMorphemes(left, right, checkFeatures: true, requireSameAllomorph: true, allomorphScope) &&
                SensesPreservingResolved(left, right));

        // Pass 5: FeatureOnly (same analysis and allomorph; senses kept; feature values differ).
        PairPass(lostCandidates, added, pairs, ReadingPairKind.FeatureOnly,
            (left, right) => SameMorphemes(left, right, checkFeatures: false, requireSameAllomorph: true, allomorphScope) &&
                ReadingDeltaBuilder.ListedSensesKept(left, right));

        // Pass 6: AllomorphChange (same analysis, features and kept senses; allomorph changed).
        PairPass(lostCandidates, added, pairs, ReadingPairKind.AllomorphChange,
            (left, right) => SameMorphemes(left, right, checkFeatures: true, requireSameAllomorph: false, allomorphScope) &&
                ReadingDeltaBuilder.ListedSensesKept(left, right));

        return new ReadingPairingResult(pairs, lostCandidates, added);
    }

    /// <summary>
    /// Evaluates one judged case for gate verdict, lost gold readings, second-reading holds, change-counter kind,
    /// and partial-loss tally inputs.
    /// </summary>
    public static WordComparisonResult CompareCase(WordComparisonInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var item = input.Item;
        var rules = input.Rules;
        var lost = input.LostSides;
        var scope = input.AllomorphScope;

        var second = (Result: SecondReading.None, Pattern: (ReadingPatternCover?)null);
        if (item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } readings)
            second = JudgeSecondReading(item, readings, rules.DeclaredSets, rules.Merges, scope, input.Pattern);

        if (lost is null && item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } rows)
        {
            var now = rows.Where(row => row.Side == Side.After).ToArray();
            lost = (rows.Where(row => row.Side == Side.Before).ToArray(), now.Length > 0 ? now : null);
        }

        var lostParse = item.NewNoParse;
        IReadOnlyList<LostReading> lostReadings = [];
        if (lost is ({ Count: > 0 } before, { } after))
        {
            var approved = ApprovedIds(item);
            // A lost Reading holds for every approved or gold word, whether or not the gate names its set.
            if (approved.Count > 0 || item.Memberships.Any(member => CompetingParse.IsGoldRole(member.Role)))
            {
                // No Reading left is a lost word; a rejected word is named by its lowercase form.
                if (after.Count > 0) lostReadings = LostFrom([.. before], [.. after], approved, rules.Merges, scope);
                else if (!input.BeforeRejected && item.Before.Completion == Completion.Complete) lostParse = true;
            }
        }

        var key = TrialWordKey.Of(item.WritingSystemId, item.Word);
        // A lowercase form that gave Readings is a finished parse of a word rejected as written.
        var finishedBefore = item.Before.Parsed == true || item.Before.Completion == Completion.Complete ||
            lost is ({ Count: > 0 }, _);
        // Inventory rejection sets Parsed == false with Stopped or Unavailable, not an unfinished search.
        var stoppedAfter = item.After.Completion is Completion.Stopped or Completion.Unavailable && item.After.Parsed != false;
        var expected = WordTrialVerdict.ExpectsCapped(item, rules.DeclaredCapped)
            ? CappedOnly(item.Before) ? WordTrialVerdict.CappedBeforeToo
                : item.Before.Parsed == true ? WordTrialVerdict.ParsedBefore : WordTrialVerdict.NoParseBefore
            : null;
        var unchangedCircumfixProjection = IsUnchangedCircumfixProjectionFailure(item, lost);
        var verdict = new WordVerdict(key, second.Result, second.Pattern, lostParse, lostReadings, expected,
            expected is null && finishedBefore && !item.NewNoParse && !item.NewlyRejectedNegative && stoppedAfter &&
            !unchangedCircumfixProjection);

        TrialChangeKind? changeKind = null, lossKind = null;
        ReadingPairingResult? partialPairing = null;
        if (input.RetiredBefore is { Count: > 0 } retiredBefore &&
            input.RetiredAfter is { Count: > 0 } retiredAfter &&
            AllHaveSignatures(retiredBefore) && AllHaveSignatures(retiredAfter))
        {
            var (kind, loss, pairing) = CompareAnalyses(retiredBefore, retiredAfter, rules.Merges, scope);
            changeKind = kind;
            lossKind = loss;
            partialPairing = pairing;
        }

        return new WordComparisonResult(
            verdict,
            changeKind,
            lossKind,
            partialPairing,
            partialPairing?.HasSenseReduced == true,
            partialPairing?.HasAllomorphChange == true)
        {
            UnchangedCircumfixProjectionFailure = unchangedCircumfixProjection,
        };
    }

    /// <summary>
    /// Classifies a change between two complete, fully signed analysis lists using the same pairing engine as
    /// <see cref="CompareCase"/>.
    /// </summary>
    public static (TrialChangeKind? Kind, TrialChangeKind? Loss, ReadingPairingResult Pairing) CompareAnalyses(
        IReadOnlyList<ParseAnalysis> before,
        IReadOnlyList<ParseAnalysis> after,
        EntryMergeMap? merges = null,
        AllomorphMatchScope allomorphScope = AllomorphMatchScope.AffixOnly)
    {
        var oldSignatures = ExtractSignatures(before);
        var currentSignatures = ExtractSignatures(after);
        var oldDistinct = DistinctIdCount(oldSignatures);
        var currentDistinct = DistinctIdCount(currentSignatures);
        var pairing = PairReadings(oldSignatures, currentSignatures, merges, allomorphScope);
        if (pairing.Lost.Count == 0 && pairing.Added.Count == 0 &&
            !pairing.HasFeatureOnly && !pairing.HasSenseReduced && !pairing.HasAllomorphChange)
        {
            if (oldDistinct == currentDistinct && !HasPairKind(pairing, ReadingPairKind.Merge))
                return (null, null, pairing);
            if (HasPairKind(pairing, ReadingPairKind.Merge))
                return currentDistinct < oldDistinct
                    ? (TrialChangeKind.DuplicateGone, TrialChangeKind.DuplicateGone, pairing)
                    : (null, null, pairing);
            return (null, null, pairing);
        }

        var fewer = currentDistinct < oldDistinct;
        var oldIds = oldSignatures.Select(sig => sig.Id).ToHashSet(StringComparer.Ordinal);
        TrialChangeKind AddedKind(out ReadingSignature[]? addedSigs)
        {
            var splitsAll = true;
            var anyAdded = false;
            List<ReadingSignature>? sigs = pairing.Lost.Count > 0 ? new List<ReadingSignature>() : null;
            for (var i = 0; i < after.Count; i++)
            {
                var sig = currentSignatures[i];
                if (oldIds.Contains(sig.Id)) continue;
                anyAdded = true;
                if (string.IsNullOrWhiteSpace(after[i].SplitOfListedEntry)) splitsAll = false;
                sigs?.Add(sig);
            }
            addedSigs = sigs?.ToArray();
            return anyAdded && splitsAll
                ? TrialChangeKind.SecondReadingSplitsListedWord
                : TrialChangeKind.SecondReadingAdded;
        }

        if (pairing.Lost.Count > 0)
        {
            var kind = LostReadingKinds.Of(pairing.Lost, currentSignatures);
            var addedKind = AddedKind(out var added);
            // A word that also gets a reading it did not have is said to gain, not only to lose a duplicate.
            var gains = kind == TrialChangeKind.DuplicateGone && added is { Length: > 0 } &&
                LostReadingKinds.Of(added, oldSignatures) != TrialChangeKind.DuplicateGone;
            return (gains ? addedKind : kind, kind, pairing);
        }
        if (currentDistinct > oldDistinct && pairing.Added.Count > 0)
            return (AddedKind(out _), null, pairing);
        if (fewer) return (TrialChangeKind.DuplicateGone, TrialChangeKind.DuplicateGone, pairing);
        if (pairing.HasSenseReduced) return (TrialChangeKind.AnotherMeaning, TrialChangeKind.AnotherMeaning, pairing);
        if (pairing.HasFeatureOnly || pairing.HasAllomorphChange)
            return (TrialChangeKind.OtherGrammar, TrialChangeKind.OtherGrammar, pairing);
        return (null, null, pairing);
    }

    /// <summary>
    /// Renders canonical hold sentences for <c>check</c> in <see cref="TrialGateEvaluation"/> precedence order.
    /// </summary>
    public static string? FormatHolds(
        IReadOnlyList<TrialHold> holds,
        IReadOnlyList<TrialLostCause> lostCauses,
        IReadOnlyList<string> lostHeldWords,
        ParserWorkChange work)
    {
        static string Named(TrialHold hold, string what, string remedy)
        {
            var more = hold.Count - hold.Words.Count;
            return $"{hold.Count} word(s) {what}: {string.Join(", ", hold.Words)}{(more > 0 ? $" and {more} more" : "")}. {remedy}";
        }

        const string Declare = "A Trial holds on each unless its --expect-gold-doubled file declares it.";
        return holds.Count == 0 ? null : string.Join(" ", holds.Select(hold => hold.Kind switch
        {
            TrialHoldKind.HeldWords => Named(hold, "have a new competing reading", Declare),
            TrialHoldKind.DoubledWords => Named(hold, "outside the approved words have a new double reading", Declare),
            TrialHoldKind.SplitListedWords => Named(hold, "have a new second reading that splits a listed word",
                "A Trial holds on the group unless --expect-split-listed \"<reason>\" declares it."),
            TrialHoldKind.UnidentifiedReading => Named(hold, "may have a new second reading, but a reading has no exact identity",
                "Approve the added reading to settle it."),
            TrialHoldKind.LostGoldReadings => TrialGateEvaluation.LostReadingsReason(lostCauses, lostHeldWords, int.MaxValue),
            TrialHoldKind.ParserWork => TrialGateEvaluation.WorkRise(work) +
                " A Trial holds on it unless its --expect-work \"<reason>\" declares the rise.",
            _ => throw new InvalidOperationException("A check does not judge the hold " + hold.Kind + "."),
        }));
    }

    /// <summary>True when all morphemes match on entry, MSA, inflection type, stem flag, derivation, and (if required) allomorph and features.</summary>
    internal static bool SameMorphemes(
        ReadingSignature left,
        ReadingSignature right,
        bool checkFeatures,
        bool requireSameAllomorph,
        AllomorphMatchScope allomorphScope)
    {
        if (left.Morphemes.Length != right.Morphemes.Length) return false;
        for (var i = 0; i < left.Morphemes.Length; i++)
        {
            ReadingMorpheme lm = left.Morphemes[i], rm = right.Morphemes[i];
            if (lm.EntryId != rm.EntryId || lm.MsaId != rm.MsaId ||
                lm.InflectionTypeId != rm.InflectionTypeId || lm.IsStem != rm.IsStem ||
                lm.Derivation != rm.Derivation)
                return false;
            if ((requireSameAllomorph || (allomorphScope == AllomorphMatchScope.AffixOnly && lm.IsStem)) &&
                lm.AllomorphId != rm.AllomorphId)
                return false;
            if (checkFeatures && !ReadingSignature.SameFeatures(lm.FeatureValues, rm.FeatureValues))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Case 1 guard: every resolved <see cref="ReadingMorpheme.SenseId"/> on <paramref name="before"/> must be kept
    /// (resolved identically or listed in <see cref="ReadingMorpheme.SenseCandidates"/>) on <paramref name="after"/>.
    /// Morphemes with <c>SenseId == null</c> may narrow or change their candidate set.
    /// </summary>
    internal static bool SensesPreservingResolved(ReadingSignature before, ReadingSignature after)
    {
        for (var i = 0; i < before.Morphemes.Length; i++)
        {
            var resolved = before.Morphemes[i].SenseId;
            if (resolved is null) continue;
            var kept = after.Morphemes[i];
            if (kept.SenseId != resolved && !kept.SenseCandidates.Contains(resolved, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static void PairPass(
        List<ReadingSignature> lostCandidates,
        List<ReadingSignature> added,
        List<ReadingPair> pairs,
        ReadingPairKind kind,
        Func<ReadingSignature, ReadingSignature, bool> matches)
    {
        if (lostCandidates.Count == 0 || added.Count == 0) return;
        for (var i = 0; i < lostCandidates.Count;)
        {
            var lost = lostCandidates[i];
            var at = -1;
            for (var j = 0; j < added.Count; j++)
            {
                if (matches(lost, added[j]))
                {
                    at = j;
                    break;
                }
            }
            if (at < 0)
            {
                i++;
                continue;
            }
            pairs.Add(new ReadingPair(lost, added[at], kind));
            added.RemoveAt(at);
            lostCandidates.RemoveAt(i);
        }
    }

    private static (SecondReading Result, ReadingPatternCover? Pattern) JudgeSecondReading(
        ReviewCaseDelta item,
        IReadOnlyList<ReadingRow> readings,
        IReadOnlySet<string>? declaredSets,
        EntryMergeMap merges,
        AllomorphMatchScope scope,
        Func<ReadingPatternCover?>? pattern)
    {
        var approved = ApprovedIds(item);
        // An approved word, or one of a declared gold set, is judged as approved; any other only for a doubled reading.
        var outside = approved.Count == 0 &&
            !item.Memberships.Any(member => declaredSets?.Contains(member.SetId) == true && CompetingParse.IsGoldRole(member.Role));
        bool Unapproved(ReadingRow reading) => !reading.ExpectationIds.Any(approved.Contains);
        var before = readings.Where(reading => reading.Side == Side.Before).ToArray();
        var after = readings.Where(reading => reading.Side == Side.After).ToArray();

        var exactBefore = before.Where(HasExactIdentity).DistinctBy(reading => reading.IdentityDigest).ToArray();
        var exactAfter = after.Where(HasExactIdentity).DistinctBy(reading => reading.IdentityDigest).ToArray();
        // Same ordered morphology as a signed observation: a duplicate.
        var novelUnsignedBefore = DistinctMorphology(before.Where(reading => !HasExactIdentity(reading) &&
            !exactBefore.Any(exact => SameMorphology(exact, reading))));
        var novelUnsignedAfter = DistinctMorphology(after.Where(reading => !HasExactIdentity(reading) &&
            !exactAfter.Any(exact => SameMorphology(exact, reading))));

        var beforeSigs = exactBefore.Where(r => r.Signature is not null).Select(r => r.Signature!).ToArray();
        var afterSigs = exactAfter.Where(r => r.Signature is not null).Select(r => r.Signature!).ToArray();
        var allSigned = beforeSigs.Length == exactBefore.Length && afterSigs.Length == exactAfter.Length;
        var pairing = allSigned ? PairReadings(beforeSigs, afterSigs, merges, scope) : null;

        bool AllAddedSplit()
        {
            // Fail closed for unmarked sense-widened readings alongside split-listed ones.
            var beforeIds = exactBefore.Select(old => old.IdentityDigest).ToHashSet(StringComparer.Ordinal);
            var addedExact = exactAfter.Where(now => !beforeIds.Contains(now.IdentityDigest)).ToArray();
            var addedTotal = addedExact.Length + novelUnsignedAfter.Length;
            return addedTotal > 0 &&
                addedExact.All(reading => !string.IsNullOrWhiteSpace(reading.SplitOfListedEntry)) &&
                novelUnsignedAfter.All(reading => !string.IsNullOrWhiteSpace(reading.SplitOfListedEntry));
        }

        (SecondReading, ReadingPatternCover?) Hold(SecondReading held) =>
            pattern?.Invoke() is { Accepts: true } found ? (SecondReading.PatternExcused, (ReadingPatternCover?)found)
            : AllAddedSplit() ? (SecondReading.SplitListed, null)
            : (held, null);

        var unapprovedBefore = exactBefore.Count(Unapproved);
        var unapprovedAfter = exactAfter.Count(Unapproved);
        // An unsigned Reading may or may not be a new identity, so it widens the count it sits in.
        var mostBefore = unapprovedBefore + novelUnsignedBefore.Count(Unapproved);
        var mostAfter = unapprovedAfter + novelUnsignedAfter.Count(Unapproved);
        var morePossible = exactAfter.Length + novelUnsignedAfter.Length > exactBefore.Length + novelUnsignedBefore.Length;
        // Doubled: parsed before and keeps every Reading via exact, sense, feature, or affix match.
        var keepsAll = before.Length > 0 && novelUnsignedBefore.Length == 0 &&
            (pairing is not null
                ? pairing.Lost.Count == 0
                : exactBefore.All(old => exactAfter.Any(now => now.IdentityDigest == old.IdentityDigest)));

        if (outside)
        {
            if (keepsAll && morePossible && CompetingParse.Gains(mostBefore, mostAfter)) return Hold(SecondReading.Doubled);
            if (before.Length > 0 && novelUnsignedBefore.Length == 0 && novelUnsignedAfter.Length == 0 &&
                morePossible && CompetingParse.Gains(mostBefore, mostAfter)) return Hold(SecondReading.Doubled);
            if (before.Length > 0 && novelUnsignedBefore.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
                return (SecondReading.Undecided, null);
        }
        else if (keepsAll && CompetingParse.Gains(mostBefore, unapprovedAfter) && exactAfter.Length > exactBefore.Length)
            return Hold(SecondReading.HeldApproved);
        else if (before.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
            return novelUnsignedBefore.Length == 0 && novelUnsignedAfter.Length == 0
                ? Hold(SecondReading.HeldApproved) : (SecondReading.Undecided, null);
        return (SecondReading.None, null);
    }

    private static List<LostReading> LostFrom(
        ReadingRow[] before,
        ReadingRow[] after,
        IReadOnlySet<string> approved,
        EntryMergeMap merges,
        AllomorphMatchScope scope)
    {
        static ReadingSignature[] Signed(ReadingRow[] rows) =>
            [.. rows.Where(reading => HasExactIdentity(reading) && reading.Signature is not null).Select(reading => reading.Signature!)];
        var old = Signed(before);
        var remaining = Signed(after);
        var pairing = PairReadings(old, remaining, merges, scope);
        var result = new List<LostReading>();
        // Gold gate holds narrowed sense candidates; partialLosses counts them apart.
        IEnumerable<ReadingSignature> goldLost = pairing.Lost.Concat(
            pairing.Pairs.Where(pair => pair.Kind == ReadingPairKind.SenseReduced).Select(pair => pair.Before));
        foreach (var lost in goldLost)
        {
            var rows = before.Where(reading => reading.Signature?.Id == lost.Id).ToArray();
            // An unsigned reading with the same morphology may be this one; the report says identity is incomplete.
            if (!after.Any(now => !HasExactIdentity(now) && rows.Any(row => SameMorphology(row, now))))
                result.Add(new(lost, rows.Any(row => row.ExpectationIds.Any(approved.Contains)), old, remaining));
        }
        return result;
    }

    private static HashSet<string> ApprovedIds(ReviewCaseDelta item) =>
        item.Assertions.Where(assertion => assertion.Eligible && assertion.Approved && !assertion.WholeWordNegative)
            .Select(assertion => assertion.Id).ToHashSet(StringComparer.Ordinal);

    private static bool CappedOnly(ReviewCaseSideFacts facts) =>
        facts.Completion == Completion.Stopped && facts.StopReasons.Count > 0 &&
        facts.StopReasons.All(reason => reason is WordTrialVerdict.WorkLimitReason
            or WordTrialVerdict.MemoryLimitReason or WordTrialVerdict.CompoundDepthReason);

    private static ReadingRow[] DistinctMorphology(IEnumerable<ReadingRow> readings)
    {
        var result = new List<ReadingRow>();
        foreach (var reading in readings)
            if (!result.Any(kept => SameMorphology(kept, reading))) result.Add(reading);
        return [.. result];
    }

    private static bool HasExactIdentity(ReadingRow reading) => reading.IdentityState == IdentityState.Exact;

    // Authoritative morph IDs can rule out equality when a Reading lacks a signature.
    private static bool SameMorphology(ReadingRow left, ReadingRow right) =>
        left.Morphs.Count == right.Morphs.Count && left.Morphs.Zip(right.Morphs).All(pair =>
            pair.First.Form == pair.Second.Form &&
            Guid.Parse(pair.First.FormId!) == Guid.Parse(pair.Second.FormId!) &&
            Guid.Parse(pair.First.MsaId!) == Guid.Parse(pair.Second.MsaId!) &&
            pair.First.InflTypeIds.Select(Guid.Parse).SequenceEqual(pair.Second.InflTypeIds.Select(Guid.Parse)));

    private static bool AllHaveSignatures(IReadOnlyList<ParseAnalysis> readings)
    {
        for (var i = 0; i < readings.Count; i++)
            if (readings[i].Signature is null) return false;
        return true;
    }

    private static ReadingSignature[] ExtractSignatures(IReadOnlyList<ParseAnalysis> readings)
    {
        var result = new ReadingSignature[readings.Count];
        for (var i = 0; i < readings.Count; i++)
            result[i] = readings[i].Signature!;
        return result;
    }

    private static bool HasPairKind(ReadingPairingResult pairing, ReadingPairKind kind)
    {
        for (var i = 0; i < pairing.Pairs.Count; i++)
            if (pairing.Pairs[i].Kind == kind) return true;
        return false;
    }

    private static bool ContainsId(IReadOnlyList<ReadingSignature> list, string id)
    {
        for (var i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Id, id, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool ContainsListId(List<ReadingSignature> list, string id)
    {
        for (var i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Id, id, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool ContainsExactPair(List<ReadingPair> pairs, string id)
    {
        for (var i = 0; i < pairs.Count; i++)
            if (pairs[i].Kind == ReadingPairKind.Exact && string.Equals(pairs[i].Before.Id, id, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static ReadingSignature? FindById(IReadOnlyList<ReadingSignature> list, string id)
    {
        for (var i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Id, id, StringComparison.Ordinal)) return list[i];
        return null;
    }

    private static int DistinctIdCount(ReadingSignature[] signatures)
    {
        if (signatures.Length <= 1) return signatures.Length;
        if (signatures.Length <= 8)
        {
            var count = 0;
            for (var i = 0; i < signatures.Length; i++)
            {
                var id = signatures[i].Id;
                var seen = false;
                for (var j = 0; j < i; j++)
                {
                    if (string.Equals(signatures[j].Id, id, StringComparison.Ordinal))
                    {
                        seen = true;
                        break;
                    }
                }
                if (!seen) count++;
            }
            return count;
        }
        var set = new HashSet<string>(signatures.Length, StringComparer.Ordinal);
        for (var i = 0; i < signatures.Length; i++) set.Add(signatures[i].Id);
        return set.Count;
    }

    /// <summary>
    /// True when both sides have <see cref="Completion.Unavailable"/>, outcome <c>analysed</c>, empty stop
    /// reasons, identical resolved readings, and the same circumfix projection-failure pattern after normalizing
    /// volatile allomorph ordinals.
    /// </summary>
    /// <remarks>
    /// Volatile ordinals shift whenever an unrelated entry is added or removed, so raw detail equality fails on
    /// unchanged pre-existing circumfix projection failures; matching normalized failure text alongside resolved
    /// reading identities avoids waiving real changes, new failures, or parse stops.
    /// </remarks>
    internal static bool IsUnchangedCircumfixProjectionFailure(
        ReviewCaseDelta item,
        (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After)? lost = null)
    {
        if (item.NewNoParse || item.NewlyRejectedNegative) return false;
        if (item.Before.Completion != Completion.Unavailable || item.After.Completion != Completion.Unavailable)
            return false;
        if (!string.Equals(item.Before.Outcome, "analysed", StringComparison.Ordinal) ||
            !string.Equals(item.After.Outcome, "analysed", StringComparison.Ordinal))
            return false;
        if (item.Before.StopReasons.Count != 0 || item.After.StopReasons.Count != 0)
            return false;
        if (!TryNormalizeCircumfixProjectionDetails(item.Before.StopDetails, out var beforeDetails) ||
            !TryNormalizeCircumfixProjectionDetails(item.After.StopDetails, out var afterDetails) ||
            !beforeDetails.SequenceEqual(afterDetails, StringComparer.Ordinal))
            return false;

        IReadOnlyList<ReadingRow>? beforeReadings;
        IReadOnlyList<ReadingRow>? afterReadings;
        if (item.Before.Parsed == true && item.After.Parsed == true)
        {
            if (item.Readings is { } rows)
            {
                beforeReadings = rows.Where(row => row.Side == Side.Before).ToArray();
                afterReadings = rows.Where(row => row.Side == Side.After).ToArray();
            }
            else if (lost is ({ } lostBefore, { } lostAfter))
            {
                beforeReadings = lostBefore;
                afterReadings = lostAfter;
            }
            else
            {
                return false;
            }
        }
        else if (item.Before.Parsed is null && item.After.Parsed is null && lost is ({ } twinBefore, { } twinAfter))
        {
            beforeReadings = twinBefore;
            afterReadings = twinAfter;
        }
        else
        {
            return false;
        }

        return beforeReadings is not null && afterReadings is not null &&
            SameResolvedReadings(beforeReadings, afterReadings);
    }

    private static bool TryNormalizeCircumfixProjectionDetails(
        IReadOnlyList<string>? details,
        out string[] normalized)
    {
        if (details is not { Count: > 0 })
        {
            normalized = [];
            return false;
        }
        var result = new string[details.Count];
        var pattern = CircumfixProjectionPattern();
        for (var i = 0; i < details.Count; i++)
        {
            var match = pattern.Match(details[i]);
            if (!match.Success)
            {
                normalized = [];
                return false;
            }
            result[i] = "circumfix allomorph ordinal * is missing occurrence " + match.Groups["occ"].Value;
        }
        Array.Sort(result, StringComparer.Ordinal);
        normalized = result;
        return true;
    }

    private static bool SameResolvedReadings(IReadOnlyList<ReadingRow> before, IReadOnlyList<ReadingRow> after)
    {
        if (before.Count == 0 || before.Count != after.Count) return false;
        var allSigned = before.All(row => row.Signature is not null) && after.All(row => row.Signature is not null);
        if (allSigned)
        {
            var beforeIds = before.Select(row => row.Signature!.Id).Order(StringComparer.Ordinal).ToArray();
            var afterIds = after.Select(row => row.Signature!.Id).Order(StringComparer.Ordinal).ToArray();
            return beforeIds.SequenceEqual(afterIds, StringComparer.Ordinal);
        }
        var noneSigned = before.All(row => row.Signature is null) && after.All(row => row.Signature is null);
        if (!noneSigned) return false;
        return TryMorphKeys(before, out var beforeKeys) &&
            TryMorphKeys(after, out var afterKeys) &&
            beforeKeys.SequenceEqual(afterKeys, StringComparer.Ordinal);
    }

    private static bool TryMorphKeys(IReadOnlyList<ReadingRow> rows, out string[] keys)
    {
        keys = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var morphs = rows[i].Morphs;
            if (morphs.Count == 0) return false;
            var parts = new string[morphs.Count];
            for (var m = 0; m < morphs.Count; m++)
            {
                var morph = morphs[m];
                if (string.IsNullOrEmpty(morph.FormId) || string.IsNullOrEmpty(morph.MsaId)) return false;
                parts[m] = string.Concat(
                    morph.FormId, "\u001f", morph.MsaId, "\u001f",
                    string.Join('\u001e', morph.InflTypeIds), "\u001f", morph.Form);
            }
            keys[i] = string.Join('\u001d', parts);
        }
        Array.Sort(keys, StringComparer.Ordinal);
        return true;
    }

    [GeneratedRegex(@"^circumfix allomorph ordinal [0-9]+ is missing occurrence (?<occ>[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CircumfixProjectionPattern();
}
