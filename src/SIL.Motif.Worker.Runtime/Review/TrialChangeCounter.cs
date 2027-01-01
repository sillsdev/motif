using System.Text;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Counts what a Trial did to each word's readings during the one pass that already goes over the words, and keeps the
/// readings of the words the Trial page may name.
/// </summary>
internal sealed class TrialChangeCounter(
    Func<IReadOnlySet<string>, (IReadOnlyDictionary<string, long>? Uses, string? DefaultWritingSystem)>? usesLoader,
    EntryMergeMap merges,
    Func<string, string, bool>? isElsewhere)
{
    private readonly Dictionary<string, Change> _changes = new(StringComparer.Ordinal);
    private readonly string? _knownDefaultWs;
    private HashSet<string>? _elsewhere;
    private bool _incomplete;

    // For tests that pass a pre-built map directly.
    internal TrialChangeCounter(IReadOnlyDictionary<string, long>? uses, EntryMergeMap merges,
        string? defaultWritingSystem = null)
        : this(uses is null ? null : _ => (uses, defaultWritingSystem), merges, isElsewhere: null) =>
        _knownDefaultWs = defaultWritingSystem;

    private sealed record Change(string Word, TrialChangeKind Kind, string? WritingSystemId,
        IReadOnlyList<ParseAnalysis> Before, IReadOnlyList<ParseAnalysis> After);

    private static string AsFormC(string word) =>
        word.IsNormalized(NormalizationForm.FormC) ? word : word.Normalize(NormalizationForm.FormC);

    private static string AsFormD(string word) =>
        word.IsNormalized(NormalizationForm.FormD) ? word : word.Normalize(NormalizationForm.FormD);

    /// <summary>Counts one case, and says what a word that keeps a reading lost.</summary>
    internal TrialChangeKind? Add(ReviewCaseDelta item, ParseWordEvidence? before, ParseWordEvidence? after)
    {
        var key = AsFormC(item.Word);
        if (item.WritingSystemId is { Length: > 0 } writingSystem)
            TrackWritingSystem(key, writingSystem);
        var unsegmentedBefore = ReviewCaseClassifier.InventoryRejected(before, item.Word);
        var unsegmentedAfter = ReviewCaseClassifier.InventoryRejected(after, item.Word);
        if (unsegmentedBefore && unsegmentedAfter) return null;
        if (unsegmentedAfter)
        {
            Keep(key, TrialChangeKind.CannotBeSegmented, item.WritingSystemId,
                ReviewCaseClassifier.Observe(before, item.Word).Readings, []);
            return null;
        }
        if (item.After.Completion != Completion.Complete ||
            !unsegmentedBefore && item.Before.Completion != Completion.Complete)
        {
            Keep(key, TrialChangeKind.NotCompared, item.WritingSystemId, [], []);
            return null;
        }
        var old = ReviewCaseClassifier.Observe(before, item.Word).Readings;
        var current = ReviewCaseClassifier.Observe(after, item.Word).Readings;
        if (old.Count == 0 && current.Count == 0) return null;
        TrialChangeKind? kind, loss = null;
        if (old.Count == 0) kind = TrialChangeKind.NowRead;
        else if (current.Count == 0) kind = TrialChangeKind.CannotBeRead;
        else if (!AllHaveSignatures(old) || !AllHaveSignatures(current))
        {
            _incomplete = true;
            return null;
        }
        else (kind, loss) = Compare(old, current);
        if (kind is not { } found) return null;
        Keep(key, found, item.WritingSystemId, old, current);
        return loss;
    }

    private void TrackWritingSystem(string key, string writingSystem)
    {
        if (_knownDefaultWs is not null && writingSystem != _knownDefaultWs)
            (_elsewhere ??= new HashSet<string>(StringComparer.Ordinal)).Add(key);
    }

    private bool IsElsewhere(string key, string defaultWritingSystem) =>
        _knownDefaultWs is not null
            ? _elsewhere?.Contains(key) == true
            : isElsewhere?.Invoke(key, defaultWritingSystem) == true;

    private static bool AllHaveSignatures(IReadOnlyList<ParseAnalysis> readings)
    {
        for (var i = 0; i < readings.Count; i++)
            if (readings[i].Signature is null) return false;
        return true;
    }

    // A word with several cases is counted once, by its most serious change.
    private void Keep(string word, TrialChangeKind kind, string? writingSystemId,
        IReadOnlyList<ParseAnalysis> before, IReadOnlyList<ParseAnalysis> after)
    {
        if (!_changes.TryGetValue(word, out var held) || kind < held.Kind)
            _changes[word] = new(word, kind, writingSystemId, before, after);
    }

    private static ReadingSignature[] ExtractSignatures(IReadOnlyList<ParseAnalysis> readings)
    {
        var result = new ReadingSignature[readings.Count];
        for (var i = 0; i < readings.Count; i++)
            result[i] = readings[i].Signature!;
        return result;
    }

    private static bool ContainsId(ReadingSignature[] signatures, string id)
    {
        for (var i = 0; i < signatures.Length; i++)
            if (string.Equals(signatures[i].Id, id, StringComparison.Ordinal)) return true;
        return false;
    }

    private static int DistinctIdCount(ReadingSignature[] signatures)
    {
        if (signatures.Length <= 1) return signatures.Length;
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

    private static bool SameIdSet(ReadingSignature[] left, ReadingSignature[] right)
    {
        for (var i = 0; i < left.Length; i++)
            if (!ContainsId(right, left[i].Id)) return false;
        for (var i = 0; i < right.Length; i++)
            if (!ContainsId(left, right[i].Id)) return false;
        return true;
    }

    private (TrialChangeKind? Kind, TrialChangeKind? Loss) Compare(IReadOnlyList<ParseAnalysis> old,
        IReadOnlyList<ParseAnalysis> current)
    {
        var oldSignatures = ExtractSignatures(old);
        var currentSignatures = ExtractSignatures(current);
        int oldDistinct, currentDistinct;
        HashSet<string>? oldIds = null;
        if (oldSignatures.Length <= 8 && currentSignatures.Length <= 8)
        {
            if (SameIdSet(oldSignatures, currentSignatures)) return (null, null);
            oldDistinct = DistinctIdCount(oldSignatures);
            currentDistinct = DistinctIdCount(currentSignatures);
        }
        else
        {
            oldIds = new HashSet<string>(oldSignatures.Length, StringComparer.Ordinal);
            for (var i = 0; i < oldSignatures.Length; i++) oldIds.Add(oldSignatures[i].Id);
            var currentIds = new HashSet<string>(currentSignatures.Length, StringComparer.Ordinal);
            for (var i = 0; i < currentSignatures.Length; i++) currentIds.Add(currentSignatures[i].Id);
            if (oldIds.SetEquals(currentIds)) return (null, null);
            oldDistinct = oldIds.Count;
            currentDistinct = currentIds.Count;
        }
        var (lost, featureOnly) = LostReadingPairing.Split(oldSignatures, currentSignatures);
        var fewer = currentDistinct < oldDistinct;
        // A reading that only a merge of entries or senses took away left its duplicate behind.
        if (lost.Count > 0 && !merges.IsEmpty &&
            LostReadingPairing.Split(oldSignatures, currentSignatures, merges).Lost.Count == 0)
            return fewer ? (TrialChangeKind.DuplicateGone, TrialChangeKind.DuplicateGone) : (null, null);
        bool InOld(string id) => oldIds is not null ? oldIds.Contains(id) : ContainsId(oldSignatures, id);
        TrialChangeKind AddedKind(out ReadingSignature[]? addedSigs)
        {
            var splitsAll = true;
            var anyAdded = false;
            List<ReadingSignature>? sigs = lost.Count > 0 ? new List<ReadingSignature>() : null;
            for (var i = 0; i < current.Count; i++)
            {
                var sig = currentSignatures[i];
                if (InOld(sig.Id)) continue;
                anyAdded = true;
                if (string.IsNullOrWhiteSpace(current[i].SplitOfListedEntry)) splitsAll = false;
                sigs?.Add(sig);
            }
            addedSigs = sigs?.ToArray();
            return anyAdded && splitsAll
                ? TrialChangeKind.SecondReadingSplitsListedWord
                : TrialChangeKind.SecondReadingAdded;
        }
        if (lost.Count > 0)
        {
            var kind = LostReadingKinds.Of(lost, currentSignatures);
            var addedKind = AddedKind(out var added);
            // A word that also gets a reading it did not have is said to gain, not only to lose a duplicate.
            var gains = kind == TrialChangeKind.DuplicateGone && added is { Length: > 0 } &&
                LostReadingKinds.Of(added, oldSignatures) != TrialChangeKind.DuplicateGone;
            return (gains ? addedKind : kind, kind);
        }
        if (currentDistinct > oldDistinct)
            return (AddedKind(out _), null);
        if (fewer) return (TrialChangeKind.DuplicateGone, TrialChangeKind.DuplicateGone);
        // Readings that came back with other feature values keep their entries and senses.
        return featureOnly.Count > 0 ? (TrialChangeKind.OtherGrammar, TrialChangeKind.OtherGrammar) : (null, null);
    }

    /// <summary>The facts to store: each kind's words, and the words behind the gate's holds.</summary>
    /// <param name="expectedLosses">The lost words the Trial's declarations name.</param>
    /// <param name="questions">The words each hold asks about.</param>
    internal TrialChangeFacts Facts(IReadOnlyCollection<string> expectedLosses,
        IEnumerable<(TrialHoldKind Hold, IReadOnlyList<string> Words)> questions)
    {
        var questionList = questions as IReadOnlyList<(TrialHoldKind Hold, IReadOnlyList<string> Words)>
            ?? questions.ToArray();
        IReadOnlyDictionary<string, long>? uses = null;
        string? defaultWritingSystem = null;
        if (usesLoader is not null && (_changes.Count > 0 || questionList.Count > 0))
        {
            var needed = new HashSet<string>(_changes.Count, StringComparer.Ordinal);
            foreach (var word in _changes.Keys) needed.Add(AsFormD(word));
            for (var i = 0; i < questionList.Count; i++)
            {
                var qWords = questionList[i].Words;
                for (var j = 0; j < qWords.Count; j++) needed.Add(AsFormD(AsFormC(qWords[j])));
            }
            if (needed.Count > 0)
                (uses, defaultWritingSystem) = usesLoader(needed);
        }
        var expected = new HashSet<string>(expectedLosses.Count, StringComparer.Ordinal);
        foreach (var word in expectedLosses) expected.Add(AsFormC(word));
        var kinds = _changes.Values.GroupBy(change => change.Kind).OrderBy(group => group.Key)
            .Select(group => new TrialKindCount(group.Key, Group(group.Select(change => change.Word), uses, defaultWritingSystem),
                group.Key is TrialChangeKind.CannotBeRead or TrialChangeKind.CannotBeSegmented
                    ? group.Count(change => expected.Contains(change.Word)) : null))
            .ToArray();
        return new TrialChangeFacts(kinds, questionList
            .Select(question => new TrialQuestionWords(question.Hold, Group(question.Words, uses, defaultWritingSystem))).ToArray())
        {
            Incomplete = _incomplete,
        };
    }

    private TrialWordGroup Group(IEnumerable<string> words, IReadOnlyDictionary<string, long>? uses,
        string? defaultWritingSystem)
    {
        var distinct = words.Select(AsFormC).Distinct(StringComparer.Ordinal)
            .Select(word => (Word: word, Uses: UsesOf(word, uses, defaultWritingSystem))).ToArray();
        var top = distinct.OrderByDescending(item => item.Uses ?? 0).ThenBy(item => item.Word, StringComparer.Ordinal)
            .Take(TrialChangeFacts.WordsKept)
            .Select(item => new TrialChangeWord(item.Word, item.Uses, Readings(item.Word, before: true),
                Readings(item.Word, before: false)))
            .ToArray();
        return new TrialWordGroup(distinct.Length,
            distinct.Any(item => item.Uses is null) ? null : distinct.Sum(item => item.Uses!.Value), top);
    }

    // No count is zero uses, except for a word of another writing system, which the counts may simply not hold.
    private long? UsesOf(string word, IReadOnlyDictionary<string, long>? uses, string? defaultWritingSystem) =>
        uses is null ? null
        : uses.TryGetValue(AsFormD(word), out var count) ? count
        : defaultWritingSystem is not null && IsElsewhere(word, defaultWritingSystem) ? null
        : 0;

    private IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> Readings(string word, bool before)
    {
        if (!_changes.TryGetValue(word, out var change)) return [];
        var (own, other) = before ? (change.Before, change.After) : (change.After, change.Before);
        var otherIds = other.Select(reading => reading.Signature?.Id).ToHashSet(StringComparer.Ordinal);
        // The readings only one side has come first, so the ones kept show the change.
        return own.Select(reading => reading.Signature).OfType<ReadingSignature>().DistinctBy(reading => reading.Id)
            .OrderBy(reading => otherIds.Contains(reading.Id)).ThenBy(reading => reading.Id, StringComparer.Ordinal)
            .Take(TrialChangeFacts.ReadingsKept)
            .Select(reading => (IReadOnlyList<TrialMorphemeIds>)reading.Morphemes
                .Select(morpheme => new TrialMorphemeIds(morpheme.EntryId, morpheme.SenseId)).ToArray())
            .ToArray();
    }
}
