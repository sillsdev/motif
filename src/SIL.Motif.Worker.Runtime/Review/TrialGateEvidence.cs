using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Retains named gate facts without keeping every case's full parse and review detail in memory.</summary>
internal sealed class TrialGateEvidence
{
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly HashSet<string> _noParse = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approved = new(StringComparer.Ordinal);
    private readonly List<TrialLostReading> _readings = [];
    private readonly List<TrialStoppedWord> _stopped = [];
    private readonly HashSet<string> _blockingStopped = new(StringComparer.Ordinal);

    internal void Add(ReviewCaseDelta item, IReadOnlySet<string>? declaredSets)
    {
        if (item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } readings)
            AddSecondReadingEvidence(item, readings, declaredSets);
        if (item.NewNoParse) _noParse.Add(item.Word);
        if (item.NewApprovedLoss) _approved.Add(item.Word);
        foreach (var reading in item.ReadingLosses)
            _readings.Add(new TrialLostReading(item.Word, item.CaseKey, reading.ReadingIdentity,
                reading.Approved, reading.ReferenceConfirmed, reading.AssertionIds));
        foreach (var (side, facts) in new[] { (Side.Before, item.Before), (Side.After, item.After) })
            if (facts.Completion is Completion.Stopped or Completion.Unavailable)
                _stopped.Add(new TrialStoppedWord(item.CaseKey, item.Word, side, facts.StopReasons, facts.StopDetails ?? []) { Outcome = facts.Outcome });
        if (item.Before.Parsed == true && !item.NewNoParse &&
            item.After.Completion is Completion.Stopped or Completion.Unavailable)
            _blockingStopped.Add(item.Word);
    }

    private void AddSecondReadingEvidence(ReviewCaseDelta item, IReadOnlyList<ReadingRow> readings, IReadOnlySet<string>? declaredSets)
    {
        var approved = item.Assertions.Where(assertion => assertion.Eligible && assertion.Approved && !assertion.WholeWordNegative)
            .Select(assertion => assertion.Id).ToHashSet(StringComparer.Ordinal);
        // A word of a declared gold set is always held to the rule; any other word only with an approval.
        if (approved.Count == 0 && !item.Memberships.Any(member => declaredSets?.Contains(member.SetId) == true && CompetingParse.IsGoldRole(member.Role))) return;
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
        // Doubled: parsed before and keeps every Reading.
        var keepsAll = before.Length > 0 && novelUnsignedBefore.Length == 0 &&
            exactBefore.All(old => exactAfter.Any(now => now.IdentityDigest == old.IdentityDigest));
        if (keepsAll && CompetingParse.Gains(mostBefore, unapprovedAfter) && exactAfter.Length > exactBefore.Length)
            _held.Add(item.Word);
        else if (before.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
            HoldIdentityUnavailable = true;
    }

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
            Guid.Parse(pair.First.FormId!) == Guid.Parse(pair.Second.FormId!) &&
            Guid.Parse(pair.First.MsaId!) == Guid.Parse(pair.Second.MsaId!) &&
            pair.First.InflTypeIds.Select(Guid.Parse).SequenceEqual(pair.Second.InflTypeIds.Select(Guid.Parse)));

    internal IReadOnlyList<string> HeldWords => _held.Order(StringComparer.Ordinal).ToArray();
    internal bool HoldIdentityUnavailable { get; private set; }

    internal TrialLosses Losses => new(_noParse.Order(StringComparer.Ordinal).ToArray(),
        _approved.Order(StringComparer.Ordinal).ToArray(),
        _readings.OrderBy(item => item.Word, StringComparer.Ordinal).ThenBy(item => item.ReadingIdentity, StringComparer.Ordinal).ToArray());
    internal IReadOnlyList<TrialStoppedWord> StoppedWords => _stopped;
    internal IReadOnlyList<string> BlockingStoppedWords => _blockingStopped.Order(StringComparer.Ordinal).ToArray();
}
