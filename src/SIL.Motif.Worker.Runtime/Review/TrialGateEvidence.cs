using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Retains named gate facts without keeping every case's full parse and review detail in memory.</summary>
internal sealed class TrialGateEvidence
{
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly HashSet<string> _doubled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _splitListed = new(StringComparer.Ordinal);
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
    private readonly HashSet<string> _depthStopped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declaredCapped;
    private readonly Dictionary<string, string> _expectedCapped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _expectedCappedReasons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declaredSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Word, string Status)> _gainTargets;

    /// <param name="declaredCapped">The words the author declared as expected to stop on a parser budget (work limit, memory limit or compound depth).</param>
    /// <param name="declaredGain">The words the author declared as expected to be gained.</param>
    internal TrialGateEvidence(IEnumerable<string>? declaredCapped = null, IEnumerable<string>? declaredGain = null)
    {
        _declaredCapped = (declaredCapped ?? []).Select(Key).ToHashSet(StringComparer.Ordinal);
        _gainTargets = (declaredGain ?? []).Where(word => word.Length > 0).GroupBy(Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (group.First(), GainTargets.NotGained), StringComparer.Ordinal);
    }

    private static string Key(string word) => TrialWordKey.Spelling(word);

    /// <summary>True when the word was declared expected-capped and every unmeasured side stopped on a parser budget (work limit, memory limit or compound depth) alone.</summary>
    internal bool ExcusesIncomplete(ReviewCaseDelta item, bool beforeRejected) =>
        WordTrialVerdict.ExcusesIncomplete(item, _declaredCapped, beforeRejected);

    /// <summary>True when the word was declared expected-capped and its After parse stopped on a parser budget alone.</summary>
    internal bool ExpectsCapped(ReviewCaseDelta item) => WordTrialVerdict.ExpectsCapped(item, _declaredCapped);

    /// <summary>Adds a lowercase form to the words that lost their parse.</summary>
    internal void AddLostForm(string form) => _noParse.Add(form);

    /// <summary>The merges the change makes; a reading carried into a merged entry is not lost.</summary>
    internal EntryMergeMap Merges { get; init; } = EntryMergeMap.Empty;

    /// <summary>Builds the <see cref="WordRules"/> matching this evidence collector for <see cref="WordComparisonEngine"/>.</summary>
    internal WordRules RulesFor(IReadOnlySet<string>? declaredSets) => new(Merges, declaredSets, _declaredCapped);

    /// <param name="item">The judged case.</param>
    /// <param name="declaredSets">The word sets the gate names.</param>
    /// <param name="lost">What each side gives to judge lost readings by (<see cref="LostReadingSides"/>); null judges the case's own readings.</param>
    /// <param name="pattern">Asked only about a word that would be held as doubled; an accepting pattern excuses it.</param>
    /// <param name="beforeRejected">True when the word as written was rejected by the phoneme inventory before the change; a full loss is then named by its lowercase form.</param>
    internal void Add(ReviewCaseDelta item, IReadOnlySet<string>? declaredSets,
        (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After)? lost = null,
        Func<ReadingPatternCover?>? pattern = null,
        bool beforeRejected = false) =>
        AddVerdict(item, WordComparisonEngine.CompareCase(new WordComparisonInput(
            item, new WordRules(Merges, declaredSets, _declaredCapped), lost, pattern, beforeRejected)).Verdict);

    /// <summary>Records one case using a precomputed <see cref="WordVerdict"/> from <see cref="WordComparisonEngine"/>.</summary>
    internal void AddVerdict(ReviewCaseDelta item, WordVerdict verdict)
    {
        switch (verdict.SecondReading)
        {
            case SecondReading.HeldApproved: _held.Add(item.Word); break;
            case SecondReading.Doubled: _doubled.Add(item.Word); break;
            case SecondReading.SplitListed: _splitListed.Add(item.Word); break;
            case SecondReading.Undecided: _undecided.Add(item.Word); break;
            case SecondReading.PatternExcused: _patterned.TryAdd(item.Word, verdict.Pattern!); break;
        }
        foreach (var reading in verdict.LostReadings)
        {
            _lost.Add((item.Word, reading.Lost, reading.Approved, reading.Remaining));
            if (!_lostWordReadings.TryGetValue(item.Word, out var readings))
                _lostWordReadings[item.Word] = readings = (new SortedSet<string>(StringComparer.Ordinal),
                    new SortedSet<string>(StringComparer.Ordinal));
            readings.Old.UnionWith(reading.Before.Select(before => before.Id));
            readings.New.UnionWith(reading.Remaining.Select(now => now.Id));
        }
        if (verdict.LostParse) _noParse.Add(item.Word);
        if (item.NewApprovedLoss) _approved.Add(item.Word);
        foreach (var reading in item.ReadingLosses)
            _readings.Add(new TrialLostReading(item.Word, item.CaseKey, reading.ReadingIdentity,
                reading.Approved, reading.ReferenceConfirmed, reading.AssertionIds));
        foreach (var (side, facts) in new[] { (Side.Before, item.Before), (Side.After, item.After) })
            if (facts.Completion is Completion.Stopped or Completion.Unavailable)
                NoteStopped(new TrialStoppedWord(item.CaseKey, item.Word, side, facts.StopReasons, facts.StopDetails ?? []) { Outcome = facts.Outcome },
                    item.WritingSystemId);
        NoteGainTarget(item);
        if (_declaredCapped.Contains(verdict.Key.Word)) _declaredSeen.Add(verdict.Key.Word);
        if (verdict.ExpectedCapped is { } state) NoteExpectedCapped(item, state);
        if (verdict.BlockingStop) _blockingStopped.Add(item.Word);
    }

    // Only the first stopped case per word, side and writing system is counted and kept, bounded in memory.
    private void NoteStopped(TrialStoppedWord stopped, string? writingSystemId)
    {
        var entry = (stopped, writingSystemId);
        if (stopped.Side == Side.After && stopped.Reasons.Contains(ParseEnding.Depth)) _depthStopped.Add(stopped.Word);
        HasBudgetStop |= TrialGateEvaluation.IsBudgetStop(stopped.Reasons);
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
    private void NoteExpectedCapped(ReviewCaseDelta item, string state)
    {
        var rank = new[] { WordTrialVerdict.NoParseBefore, WordTrialVerdict.ParsedBefore, WordTrialVerdict.CappedBeforeToo };
        if (!_expectedCappedReasons.TryGetValue(item.Word, out var reasons))
            _expectedCappedReasons[item.Word] = reasons = new SortedSet<string>(StringComparer.Ordinal);
        reasons.UnionWith(item.After.StopReasons);
        if (!_expectedCapped.TryGetValue(item.Word, out var held) || Array.IndexOf(rank, state) > Array.IndexOf(rank, held))
            _expectedCapped[item.Word] = state;
    }

    /// <summary>
    /// The lost readings of gold words under <paramref name="declared"/>: the declared lines first, then the causes nothing
    /// covers, approved and most words first. A line naming the word wins over one naming a cause.
    /// </summary>
    internal LostReadings LostCauses(IReadOnlyList<(string What, string Reason)> declared)
    {
        var groups = new Dictionary<(string What, string? Reason), (SortedSet<string> Words, HashSet<string> Approved)>();
        var held = new SortedSet<string>(StringComparer.Ordinal);
        var named = new SortedSet<string>(StringComparer.Ordinal);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (word, lost, approved, remaining) in _lost)
        {
            var matches = declared.Where(item => LostReadingCauses.IsCause(item.What)
                ? LostReadingCauses.Contains(lost, item.What) : item.What == Key(word)).ToArray();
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

    /// <summary>The words no hold names because a pattern accepts their double, grouped by that pattern.</summary>
    internal IReadOnlyList<TrialPatternExcused> PatternExcused =>
        [.. _patterned.Where(pair => !_held.Contains(pair.Key) && !_doubled.Contains(pair.Key) && !_splitListed.Contains(pair.Key))
            .GroupBy(pair => (pair.Value.PatternId, pair.Value.Name))
            .OrderBy(group => group.Key.PatternId, StringComparer.Ordinal)
            .Select(group => new TrialPatternExcused(group.Key.PatternId, group.Key.Name, group.Count(),
                [.. group.Select(pair => pair.Key).Order(StringComparer.Ordinal).Take(TrialGateEvaluation.MaxNamedHeldWords)]))];

    internal IReadOnlyList<string> HeldWords => _held.Order(StringComparer.Ordinal).ToArray();
    /// <summary>Words outside the approved and gold words that parsed before and gained more Readings after, in no case held as approved.</summary>
    internal IReadOnlyList<string> DoubledWords => _doubled.Except(_held).Order(StringComparer.Ordinal).ToArray();
    /// <summary>Words whose every new second reading splits a listed word, in no case held for an unmarked second reading.</summary>
    internal IReadOnlyList<string> SplitListedWords
    {
        get
        {
            var other = _held.Concat(_doubled).Select(Key).ToHashSet(StringComparer.Ordinal);
            return _splitListed.Where(word => !other.Contains(Key(word))).Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal bool HoldIdentityUnavailable => _undecided.Count > 0;

    /// <summary>Approved words whose possible new second reading cannot be decided because a Reading lacks an exact identity.</summary>
    internal IReadOnlyList<string> HoldUndecidedWords => _undecided.Order(StringComparer.Ordinal).ToArray();

    internal TrialLosses Losses => new(_noParse.Order(StringComparer.Ordinal).ToArray(),
        _approved.Order(StringComparer.Ordinal).ToArray(),
        _readings.OrderBy(item => item.Word, StringComparer.Ordinal).ThenBy(item => item.ReadingIdentity, StringComparer.Ordinal).ToArray());
    internal IReadOnlyList<TrialStoppedWord> StoppedWords => _stopped.Select(entry => entry.Row).ToArray();
    internal long StoppedTotal => _stoppedTotal;
    /// <summary>Declared words that stopped at the parser work limit, memory limit or compound depth, each with the limit it hit; they do not fail the gate.</summary>
    internal IReadOnlyList<string> ExpectedCappedWords =>
        _expectedCapped.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "\t" + string.Join('+', _expectedCappedReasons[pair.Key]) + "; " + pair.Value).ToArray();

    /// <summary>Declared words that were measured and did not stop on a parser budget; reported, never a failure.</summary>
    internal IReadOnlyList<string> DeclaredCappedButParsed =>
        _declaredSeen.Where(key => !_expectedCapped.Keys.Any(word => Key(word) == key)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Every word with a side stopped at the compound depth, not only those the report keeps.</summary>
    internal IReadOnlySet<string> DepthStoppedWords => _depthStopped;

    /// <summary>Whether any stopped side is one a declaration excuses.</summary>
    internal bool HasBudgetStop { get; private set; }

    internal IReadOnlyList<string> BlockingStoppedWords => _blockingStopped.Order(StringComparer.Ordinal).ToArray();
}
