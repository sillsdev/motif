using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Retains named gate facts without keeping every case's full parse and review detail in memory.</summary>
internal sealed class TrialGateEvidence
{
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly HashSet<string> _doubled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReadingPatternCover> _patterned = new(StringComparer.Ordinal);
    private readonly HashSet<string> _undecided = new(StringComparer.Ordinal);
    private readonly List<(string Word, ReadingSignature Lost, bool Approved, IReadOnlyList<ReadingSignature> Remaining)> _lost = [];
    private readonly Dictionary<string, (SortedSet<string> Old, SortedSet<string> New)> _lostWordReadings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _noParse = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approved = new(StringComparer.Ordinal);
    private readonly List<TrialLostReading> _readings = [];
    private readonly SortedSet<(TrialStoppedWord Row, string? WritingSystemId)> _stopped = new(Comparer<(TrialStoppedWord Row, string? WritingSystemId)>.Create((left, right) =>
    {
        var byCase = string.CompareOrdinal(left.Row.CaseKey, right.Row.CaseKey);
        return byCase != 0 ? byCase : left.Row.Side.CompareTo(right.Row.Side);
    }));
    private readonly HashSet<(string Word, Side Side, string? WritingSystemId)> _stoppedSeen = [];
    private long _stoppedTotal;
    private readonly HashSet<string> _blockingStopped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declaredCapped;
    private readonly Dictionary<string, string> _expectedCapped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _expectedCappedReasons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declaredSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Word, string Status)> _gainTargets;

    /// <summary>The stop reason a word that hit the parser work limit carries.</summary>
    internal const string WorkLimitReason = "work-limit";

    /// <summary>The stop reason a word that hit the parser memory limit carries.</summary>
    internal const string MemoryLimitReason = "memory-limit";

    /// <param name="declaredCapped">The words the author declared as expected to stop on a parser budget (work or memory limit).</param>
    /// <param name="declaredGain">The words the author declared as expected to be gained.</param>
    internal TrialGateEvidence(IEnumerable<string>? declaredCapped = null, IEnumerable<string>? declaredGain = null)
    {
        _declaredCapped = (declaredCapped ?? []).Select(Key).ToHashSet(StringComparer.Ordinal);
        _gainTargets = (declaredGain ?? []).Where(word => word.Length > 0).GroupBy(Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (group.First(), GainTargets.NotGained), StringComparer.Ordinal);
    }

    private static string Key(string word) => word.Normalize(System.Text.NormalizationForm.FormC);

    private static bool CappedOnly(ReviewCaseSideFacts facts) =>
        facts.Completion == Completion.Stopped && facts.StopReasons.Count > 0 && facts.StopReasons.All(reason => reason is WorkLimitReason or MemoryLimitReason);

    /// <summary>True when the word was declared expected-capped and every unmeasured side stopped on a parser budget (work or memory limit) alone.</summary>
    internal bool ExcusesIncomplete(ReviewCaseDelta item, bool beforeRejected) =>
        _declaredCapped.Contains(Key(item.Word)) &&
        (beforeRejected || Finished(item.Before)) && Finished(item.After);

    /// <summary>True when the word was declared expected-capped and its After parse stopped on a parser budget alone.</summary>
    internal bool ExpectsCapped(ReviewCaseDelta item) => _declaredCapped.Contains(Key(item.Word)) && CappedOnly(item.After);

    private static bool Finished(ReviewCaseSideFacts side) => side.Completion == Completion.Complete || CappedOnly(side);

    /// <summary>Whether an approval or a gold set says the word should parse.</summary>
    internal static bool MeantToParse(ReviewCaseDelta item) => item.Memberships.All(member => member.Role != "negative") &&
        (item.Assertions.Any(assertion => assertion.Approved && !assertion.WholeWordNegative) ||
         item.Memberships.Any(member => CompetingParse.IsGoldRole(member.Role)));

    /// <summary>Adds a lowercase form to the words that lost their parse.</summary>
    internal void AddLostForm(string form) => _noParse.Add(form);

    /// <summary>The merges the change makes; a reading carried into a merged entry is not lost.</summary>
    internal EntryMergeMap Merges { get; init; } = EntryMergeMap.Empty;

    /// <param name="item">The judged case.</param>
    /// <param name="declaredSets">The word sets the gate names.</param>
    /// <param name="lost">What each side gives to judge lost readings by (<see cref="LostReadingSides"/>); null judges the case's own readings.</param>
    /// <param name="pattern">Asked only about a word that would be held as doubled; an accepting pattern excuses it.</param>
    /// <param name="beforeRejected">True when the word as written was rejected by the phoneme inventory before the change; a full loss is then named by its lowercase form.</param>
    internal void Add(ReviewCaseDelta item, IReadOnlySet<string>? declaredSets,
        (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After)? lost = null,
        Func<ReadingPatternCover?>? pattern = null,
        bool beforeRejected = false)
    {
        if (item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } readings)
            AddSecondReadingEvidence(item, readings, declaredSets, pattern);
        if (lost is null && item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } rows)
        {
            var now = rows.Where(row => row.Side == Side.After).ToArray();
            lost = (rows.Where(row => row.Side == Side.Before).ToArray(), now.Length > 0 ? now : null);
        }
        if (lost is ({ Count: > 0 } before, { } after)) NoteLostSides(item, before, after, beforeRejected);
        if (item.NewNoParse) _noParse.Add(item.Word);
        if (item.NewApprovedLoss) _approved.Add(item.Word);
        foreach (var reading in item.ReadingLosses)
            _readings.Add(new TrialLostReading(item.Word, item.CaseKey, reading.ReadingIdentity,
                reading.Approved, reading.ReferenceConfirmed, reading.AssertionIds));
        foreach (var (side, facts) in new[] { (Side.Before, item.Before), (Side.After, item.After) })
            if (facts.Completion is Completion.Stopped or Completion.Unavailable)
                NoteStopped(new TrialStoppedWord(item.CaseKey, item.Word, side, facts.StopReasons, facts.StopDetails ?? []) { Outcome = facts.Outcome },
                    item.WritingSystemId);
        NoteGainTarget(item);
        var declared = _declaredCapped.Contains(Key(item.Word));
        if (declared) _declaredSeen.Add(Key(item.Word));
        // A lowercase form that gave readings is a finished parse of a word rejected as written.
        var finishedBefore = item.Before.Parsed == true || item.Before.Completion == Completion.Complete ||
            lost is ({ Count: > 0 }, _);
        // Inventory rejection sets Parsed == false with Stopped or Unavailable, not an unfinished search.
        var stoppedAfter = item.After.Completion is Completion.Stopped or Completion.Unavailable && item.After.Parsed != false;
        if (declared && CappedOnly(item.After)) NoteExpectedCapped(item);
        else if (finishedBefore && !item.NewNoParse && !item.NewlyRejectedNegative && stoppedAfter)
            _blockingStopped.Add(item.Word);
    }

    // Only the first stopped case per word, side and writing system is counted and kept, bounded in memory.
    private void NoteStopped(TrialStoppedWord stopped, string? writingSystemId)
    {
        var entry = (stopped, writingSystemId);
        if (_stoppedSeen.Add((stopped.Word, stopped.Side, writingSystemId)))
        {
            _stoppedTotal++;
            _stopped.Add(entry);
            if (_stopped.Count > ReportView.StoppedWordsShown) _stopped.Remove(_stopped.Max);
            return;
        }
        // Keep the lexicographically smallest CaseKey when the same word, side and WS arrive from two sets.
        var matches = _stopped.Where(item => item.Row.Side == stopped.Side && item.Row.Word == stopped.Word &&
            item.WritingSystemId == writingSystemId).ToArray();
        if (matches.Length > 0)
        {
            var existing = matches[0];
            if (string.CompareOrdinal(stopped.CaseKey, existing.Row.CaseKey) < 0)
            {
                _stopped.Remove(existing);
                _stopped.Add(entry);
            }
        }
        else if (_stopped.Count == ReportView.StoppedWordsShown &&
                 string.CompareOrdinal(stopped.CaseKey, _stopped.Max.Row.CaseKey) < 0)
        {
            _stopped.Add(entry);
            _stopped.Remove(_stopped.Max);
        }
    }

    // A target is gained in any case that gained it, else already parsed in any case that parsed before.
    private void NoteGainTarget(ReviewCaseDelta item)
    {
        var key = Key(item.Word);
        if (!_gainTargets.TryGetValue(key, out var held)) return;
        var status = GainTargets.StatusOf(item.Before.Parsed == true, item.After.Parsed == true);
        string[] rank = [GainTargets.NotGained, GainTargets.AlreadyParsed, GainTargets.Gained];
        if (Array.IndexOf(rank, status) > Array.IndexOf(rank, held.Status)) _gainTargets[key] = (held.Word, status);
    }

    /// <summary>The declared gain targets with their status, ordered by word; null when none was declared.</summary>
    internal IReadOnlyList<GainTarget>? GainTargetRows => _gainTargets.Count == 0 ? null :
        _gainTargets.Values.OrderBy(item => item.Word, StringComparer.Ordinal).Select(item => new GainTarget(item.Word, item.Status)).ToArray();

    // The Before state rides with the word; capped before outranks parsed before.
    private void NoteExpectedCapped(ReviewCaseDelta item)
    {
        var state = CappedOnly(item.Before) ? CappedBeforeToo : item.Before.Parsed == true ? ParsedBefore : NoParseBefore;
        var rank = new[] { NoParseBefore, ParsedBefore, CappedBeforeToo };
        if (!_expectedCappedReasons.TryGetValue(item.Word, out var reasons))
            _expectedCappedReasons[item.Word] = reasons = new SortedSet<string>(StringComparer.Ordinal);
        reasons.UnionWith(item.After.StopReasons);
        if (!_expectedCapped.TryGetValue(item.Word, out var held) || Array.IndexOf(rank, state) > Array.IndexOf(rank, held))
            _expectedCapped[item.Word] = state;
    }

    internal const string CappedBeforeToo = "capped before too";
    internal const string ParsedBefore = "parsed before";
    internal const string NoParseBefore = "no parse before";

    private static HashSet<string> ApprovedIds(ReviewCaseDelta item) =>
        item.Assertions.Where(assertion => assertion.Eligible && assertion.Approved && !assertion.WholeWordNegative)
            .Select(assertion => assertion.Id).ToHashSet(StringComparer.Ordinal);

    // A lost reading holds for every approved or gold word, whether or not the gate names its set.
    private void NoteLostSides(ReviewCaseDelta item, IReadOnlyList<ReadingRow> before, IReadOnlyList<ReadingRow> after,
        bool beforeRejected)
    {
        var approved = ApprovedIds(item);
        if (approved.Count == 0 && !item.Memberships.Any(member => CompetingParse.IsGoldRole(member.Role))) return;
        // No reading left is a lost word, declared by --expect-loss; a rejected word is named by its lowercase form.
        if (after.Count > 0) NoteLostReadings(item.Word, [.. before], [.. after], approved);
        else if (!beforeRejected && item.Before.Completion == Completion.Complete) _noParse.Add(item.Word);
    }

    private void AddSecondReadingEvidence(ReviewCaseDelta item, IReadOnlyList<ReadingRow> readings, IReadOnlySet<string>? declaredSets,
        Func<ReadingPatternCover?>? pattern)
    {
        void Hold(HashSet<string> into)
        {
            if (pattern?.Invoke() is { Accepts: true } found) _patterned.TryAdd(item.Word, found);
            else into.Add(item.Word);
        }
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
        var unapprovedBefore = exactBefore.Count(Unapproved);
        var unapprovedAfter = exactAfter.Count(Unapproved);
        // An unsigned Reading may or may not be a new identity, so it widens the count it sits in.
        var mostBefore = unapprovedBefore + novelUnsignedBefore.Count(Unapproved);
        var mostAfter = unapprovedAfter + novelUnsignedAfter.Count(Unapproved);
        var morePossible = exactAfter.Length + novelUnsignedAfter.Length > exactBefore.Length + novelUnsignedBefore.Length;
        // Doubled: parsed before and keeps every Reading (including pure sense-only widenings).
        var keepsAll = before.Length > 0 && novelUnsignedBefore.Length == 0 &&
            exactBefore.All(old => exactAfter.Any(now => ReadingKept(old, now)));
        if (outside)
        {
            if (keepsAll && morePossible && CompetingParse.Gains(mostBefore, mostAfter)) Hold(_doubled);
            else if (before.Length > 0 && novelUnsignedBefore.Length == 0 && novelUnsignedAfter.Length == 0 &&
                morePossible && CompetingParse.Gains(mostBefore, mostAfter)) Hold(_doubled);
            else if (before.Length > 0 && novelUnsignedBefore.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
                _undecided.Add(item.Word);
        }
        else if (keepsAll && CompetingParse.Gains(mostBefore, unapprovedAfter) && exactAfter.Length > exactBefore.Length)
            Hold(_held);
        else if (before.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
        {
            if (novelUnsignedBefore.Length == 0 && novelUnsignedAfter.Length == 0) Hold(_held);
            else _undecided.Add(item.Word);
        }
    }

    private void NoteLostReadings(string word, ReadingRow[] before, ReadingRow[] after, IReadOnlySet<string> approved)
    {
        static ReadingSignature[] Signed(ReadingRow[] rows) =>
            [.. rows.Where(reading => HasExactIdentity(reading) && reading.Signature is not null).Select(reading => reading.Signature!)];
        var remaining = Signed(after);
        foreach (var lost in LostReadingPairing.Unpaired(Signed(before), remaining, Merges))
        {
            var rows = before.Where(reading => reading.Signature?.Id == lost.Id).ToArray();
            // The same morphemes under new feature values are the same reading.
            if (after.Any(now => now.Signature is { } signature && before.All(old => old.Signature?.Id != signature.Id) &&
                    rows.Any(old => SameMorphemesIgnoringFeatures(old, now))))
                continue;
            // An unsigned reading with the same morphology may be this one; the report says identity is incomplete.
            if (!after.Any(now => !HasExactIdentity(now) && rows.Any(old => SameMorphology(old, now))))
            {
                _lost.Add((word, lost, rows.Any(row => row.ExpectationIds.Any(approved.Contains)), remaining));
                if (!_lostWordReadings.TryGetValue(word, out var readings))
                    _lostWordReadings[word] = readings = (new SortedSet<string>(StringComparer.Ordinal),
                        new SortedSet<string>(StringComparer.Ordinal));
                readings.Old.UnionWith(Signed(before).Select(reading => reading.Id));
                readings.New.UnionWith(remaining.Select(reading => reading.Id));
            }
        }
    }

    /// <summary>
    /// The lost readings of gold words under <paramref name="declared"/>: the declared lines first, then the causes nothing
    /// covers, approved and most words first. A line naming the word wins over one naming a cause.
    /// </summary>
    internal LostReadings LostCauses(IReadOnlyList<(string What, string Reason)> declared)
    {
        static string Spelling(string word) => word.Normalize(System.Text.NormalizationForm.FormC);
        var groups = new Dictionary<(string What, string? Reason), (SortedSet<string> Words, HashSet<string> Approved)>();
        var held = new SortedSet<string>(StringComparer.Ordinal);
        var named = new SortedSet<string>(StringComparer.Ordinal);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (word, lost, approved, remaining) in _lost)
        {
            var matches = declared.Where(item => LostReadingCauses.IsCause(item.What)
                ? LostReadingCauses.Contains(lost, item.What) : item.What == Spelling(word)).ToArray();
            matched.UnionWith(matches.Select(item => item.What));
            var match = matches.OrderBy(item => LostReadingCauses.IsCause(item.What)).FirstOrDefault();
            var key = match.What is null ? (LostReadingCauses.Of(lost, remaining), (string?)null) : (match.What, match.Reason);
            if (match.What is null) held.Add(word);
            else named.Add(word);
            if (!groups.TryGetValue(key, out var group))
                groups[key] = group = (new SortedSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
            group.Words.Add(word);
            if (approved) group.Approved.Add(word);
        }
        var causes = groups
            .Select(pair => new TrialLostCause(pair.Key.What, pair.Value.Words.Count,
                pair.Value.Words.Take(TrialGateEvaluation.MaxNamedHeldWords).ToArray(), pair.Value.Approved.Count, pair.Key.Reason))
            .OrderByDescending(group => group.Reason is not null).ThenByDescending(group => group.ApprovedWordCount)
            .ThenByDescending(group => group.WordCount).ThenBy(group => group.Cause, StringComparer.Ordinal).ToArray();
        return new LostReadings(causes, [.. held], named.Where(word => !held.Contains(word)).ToArray(),
            named.Select(word => new TrialDeclaredReadings(word, [.. _lostWordReadings[word].Old], [.. _lostWordReadings[word].New]))
                .ToArray(),
            declared.Select(item => item.What).Where(what => !matched.Contains(what)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// <c>Held</c> names the words with an uncovered loss, <c>Covered</c> those whose every loss is declared, and
    /// <c>Unmatched</c> what the declared lines name that matched nothing.
    /// </summary>
    internal sealed record LostReadings(IReadOnlyList<TrialLostCause> Causes, IReadOnlyList<string> Held,
        IReadOnlyList<string> Covered, IReadOnlyList<TrialDeclaredReadings> Declared, IReadOnlyList<string> Unmatched);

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

    private static bool ReadingKept(ReadingRow old, ReadingRow now) =>
        now.IdentityDigest == old.IdentityDigest ||
        (old.Signature is { } before && now.Signature is { } after &&
            ReadingDeltaBuilder.SensesKept(before, after));

    private static bool MorphemeSensesKept(ReadingMorpheme before, ReadingMorpheme after)
    {
        var listed = before.SenseId is { } sense ? [sense] : before.SenseCandidates;
        return listed.All(item => after.SenseId == item || after.SenseCandidates.Contains(item, StringComparer.Ordinal));
    }

    private static bool SameMorphemesIgnoringFeatures(ReadingRow left, ReadingRow right)
    {
        if (left.Signature is not { } a || right.Signature is not { } b) return false;
        if (a.Morphemes.Length != b.Morphemes.Length) return false;
        for (var i = 0; i < a.Morphemes.Length; i++)
        {
            var lm = a.Morphemes[i];
            var rm = b.Morphemes[i];
            if (lm.EntryId != rm.EntryId || !MorphemeSensesKept(lm, rm) ||
                lm.MsaId != rm.MsaId || lm.AllomorphId != rm.AllomorphId ||
                lm.InflectionTypeId != rm.InflectionTypeId || lm.IsStem != rm.IsStem ||
                lm.Derivation != rm.Derivation)
                return false;
        }
        return true;
    }

    /// <summary>The words no hold names because a pattern accepts their double, grouped by that pattern.</summary>
    internal IReadOnlyList<TrialPatternExcused> PatternExcused =>
        [.. _patterned.Where(pair => !_held.Contains(pair.Key) && !_doubled.Contains(pair.Key))
            .GroupBy(pair => (pair.Value.PatternId, pair.Value.Name))
            .OrderBy(group => group.Key.PatternId, StringComparer.Ordinal)
            .Select(group => new TrialPatternExcused(group.Key.PatternId, group.Key.Name, group.Count(),
                [.. group.Select(pair => pair.Key).Order(StringComparer.Ordinal).Take(TrialGateEvaluation.MaxNamedHeldWords)]))];

    internal IReadOnlyList<string> HeldWords => _held.Order(StringComparer.Ordinal).ToArray();
    /// <summary>Words outside the approved and gold words that parsed before and gained more Readings after, in no case held as approved.</summary>
    internal IReadOnlyList<string> DoubledWords => _doubled.Except(_held).Order(StringComparer.Ordinal).ToArray();

    internal bool HoldIdentityUnavailable => _undecided.Count > 0;

    /// <summary>Approved words whose possible new second reading cannot be decided because a Reading lacks an exact identity.</summary>
    internal IReadOnlyList<string> HoldUndecidedWords => _undecided.Order(StringComparer.Ordinal).ToArray();

    internal TrialLosses Losses => new(_noParse.Order(StringComparer.Ordinal).ToArray(),
        _approved.Order(StringComparer.Ordinal).ToArray(),
        _readings.OrderBy(item => item.Word, StringComparer.Ordinal).ThenBy(item => item.ReadingIdentity, StringComparer.Ordinal).ToArray());
    internal IReadOnlyList<TrialStoppedWord> StoppedWords => _stopped.Select(entry => entry.Row).ToArray();
    internal long StoppedTotal => _stoppedTotal;
    /// <summary>Declared words that stopped at the parser work limit or memory limit, each with the limit it hit; they do not fail the gate.</summary>
    internal IReadOnlyList<string> ExpectedCappedWords =>
        _expectedCapped.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "\t" + string.Join('+', _expectedCappedReasons[pair.Key]) + "; " + pair.Value).ToArray();

    /// <summary>Declared words that were measured and did not stop on a parser budget; reported, never a failure.</summary>
    internal IReadOnlyList<string> DeclaredCappedButParsed =>
        _declaredSeen.Where(key => !_expectedCapped.Keys.Any(word => Key(word) == key)).Order(StringComparer.Ordinal).ToArray();

    internal IReadOnlyList<string> BlockingStoppedWords => _blockingStopped.Order(StringComparer.Ordinal).ToArray();
}
