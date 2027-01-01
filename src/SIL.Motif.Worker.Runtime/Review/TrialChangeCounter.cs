using System.Text;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Counts what a Trial did to each word's readings during the one pass that already goes over the words, and keeps the
/// readings of the words the Trial page may name.
/// </summary>
internal sealed class TrialChangeCounter(IReadOnlyDictionary<string, long>? uses, EntryMergeMap merges,
    string? defaultWritingSystem = null)
{
    // Words measured in another writing system, whose running words the Texts' counts do not hold.
    private readonly HashSet<string> _elsewhere = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Change> _changes = new(StringComparer.Ordinal);
    private bool _incomplete;

    private sealed record Change(string Word, TrialChangeKind Kind, IReadOnlyList<ParseAnalysis> Before,
        IReadOnlyList<ParseAnalysis> After);

    /// <summary>Counts one case, and says what a word that keeps a reading lost.</summary>
    internal TrialChangeKind? Add(ReviewCaseDelta item, ParseWordEvidence? before, ParseWordEvidence? after)
    {
        var key = item.Word.Normalize(NormalizationForm.FormC);
        if (defaultWritingSystem is not null && item.WritingSystemId is { Length: > 0 } writingSystem &&
            writingSystem != defaultWritingSystem)
            _elsewhere.Add(key);
        var unsegmentedBefore = ReviewCaseClassifier.InventoryRejected(before, item.Word);
        var unsegmentedAfter = ReviewCaseClassifier.InventoryRejected(after, item.Word);
        if (unsegmentedBefore && unsegmentedAfter) return null;
        if (unsegmentedAfter)
        {
            Keep(key, TrialChangeKind.CannotBeSegmented, ReviewCaseClassifier.Observe(before, item.Word).Readings, []);
            return null;
        }
        if (item.After.Completion != Completion.Complete ||
            !unsegmentedBefore && item.Before.Completion != Completion.Complete)
        {
            Keep(key, TrialChangeKind.NotCompared, [], []);
            return null;
        }
        var old = ReviewCaseClassifier.Observe(before, item.Word).Readings;
        var current = ReviewCaseClassifier.Observe(after, item.Word).Readings;
        if (old.Count == 0 && current.Count == 0) return null;
        TrialChangeKind? kind, loss = null;
        if (old.Count == 0) kind = TrialChangeKind.NowRead;
        else if (current.Count == 0) kind = TrialChangeKind.CannotBeRead;
        else if (old.Any(reading => reading.Signature is null) || current.Any(reading => reading.Signature is null))
        {
            _incomplete = true;
            return null;
        }
        else (kind, loss) = Compare(old, current);
        if (kind is not { } found) return null;
        Keep(key, found, old, current);
        return loss;
    }

    // A word with several cases is counted once, by its most serious change.
    private void Keep(string word, TrialChangeKind kind, IReadOnlyList<ParseAnalysis> before,
        IReadOnlyList<ParseAnalysis> after)
    {
        if (!_changes.TryGetValue(word, out var held) || kind < held.Kind)
            _changes[word] = new(word, kind, before, after);
    }

    private (TrialChangeKind? Kind, TrialChangeKind? Loss) Compare(IReadOnlyList<ParseAnalysis> old,
        IReadOnlyList<ParseAnalysis> current)
    {
        var oldSignatures = old.Select(reading => reading.Signature!).ToArray();
        var currentSignatures = current.Select(reading => reading.Signature!).ToArray();
        var oldIds = oldSignatures.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        var currentIds = currentSignatures.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        if (oldIds.SetEquals(currentIds)) return (null, null);
        var (lost, featureOnly) = LostReadingPairing.Split(oldSignatures, currentSignatures);
        var fewer = currentIds.Count < oldIds.Count;
        // A reading that only a merge of entries or senses took away left its duplicate behind.
        if (lost.Count > 0 && !merges.IsEmpty &&
            LostReadingPairing.Split(oldSignatures, currentSignatures, merges).Lost.Count == 0)
            return fewer ? (TrialChangeKind.DuplicateGone, TrialChangeKind.DuplicateGone) : (null, null);
        static TrialChangeKind AddedKind(ParseAnalysis[] added) =>
            added.Length > 0 && added.All(reading => !string.IsNullOrWhiteSpace(reading.SplitOfListedEntry))
                ? TrialChangeKind.SecondReadingSplitsListedWord
                : TrialChangeKind.SecondReadingAdded;
        if (lost.Count > 0)
        {
            var kind = LostReadingKinds.Of(lost, currentSignatures);
            var addedAnalyses = current.Where(reading => !oldIds.Contains(reading.Signature!.Id)).ToArray();
            var added = addedAnalyses.Select(reading => reading.Signature!).ToArray();
            // A word that also gets a reading it did not have is said to gain, not only to lose a duplicate.
            var gains = kind == TrialChangeKind.DuplicateGone && added.Length > 0 &&
                LostReadingKinds.Of(added, oldSignatures) != TrialChangeKind.DuplicateGone;
            return (gains ? AddedKind(addedAnalyses) : kind, kind);
        }
        if (currentIds.Count > oldIds.Count)
            return (AddedKind(current.Where(reading => !oldIds.Contains(reading.Signature!.Id)).ToArray()), null);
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
        var expected = expectedLosses.Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
        var kinds = _changes.Values.GroupBy(change => change.Kind).OrderBy(group => group.Key)
            .Select(group => new TrialKindCount(group.Key, Group(group.Select(change => change.Word)),
                group.Key is TrialChangeKind.CannotBeRead or TrialChangeKind.CannotBeSegmented
                    ? group.Count(change => expected.Contains(change.Word)) : null))
            .ToArray();
        return new TrialChangeFacts(kinds, questions
            .Select(question => new TrialQuestionWords(question.Hold, Group(question.Words))).ToArray())
        {
            Incomplete = _incomplete,
        };
    }

    private TrialWordGroup Group(IEnumerable<string> words)
    {
        var distinct = words.Select(word => word.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal)
            .Select(word => (Word: word, Uses: UsesOf(word))).ToArray();
        var top = distinct.OrderByDescending(item => item.Uses ?? 0).ThenBy(item => item.Word, StringComparer.Ordinal)
            .Take(TrialChangeFacts.WordsKept)
            .Select(item => new TrialChangeWord(item.Word, item.Uses, Readings(item.Word, before: true),
                Readings(item.Word, before: false)))
            .ToArray();
        return new TrialWordGroup(distinct.Length,
            distinct.Any(item => item.Uses is null) ? null : distinct.Sum(item => item.Uses!.Value), top);
    }

    // No count is zero uses, except for a word of another writing system, which the counts may simply not hold.
    private long? UsesOf(string word) =>
        uses is null ? null
        : uses.TryGetValue(word.Normalize(NormalizationForm.FormD), out var count) ? count
        : _elsewhere.Contains(word) ? null : 0;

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
