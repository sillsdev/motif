using System.Text;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Counts what a Trial did to each word's readings during the one pass that already goes over the words, and keeps the
/// readings of the words the Trial page may name.
/// </summary>
internal sealed class TrialChangeCounter(IReadOnlyDictionary<string, long>? uses, EntryMergeMap merges)
{
    private readonly Dictionary<string, Change> _changes = new(StringComparer.Ordinal);
    private bool _incomplete;

    private sealed record Change(string Word, TrialChangeKind Kind, IReadOnlyList<ParseAnalysis> Before,
        IReadOnlyList<ParseAnalysis> After);

    /// <summary>Counts one measured case, and says what a word that keeps a reading lost.</summary>
    internal TrialChangeKind? Add(ReviewCaseDelta item, ParseWordEvidence? before, ParseWordEvidence? after)
    {
        if (item.Before.Completion != Completion.Complete || item.After.Completion != Completion.Complete) return null;
        var old = ReviewCaseClassifier.Observe(before, item.Word).Readings;
        var current = ReviewCaseClassifier.Observe(after, item.Word).Readings;
        if (old.Count == 0 && current.Count == 0) return null;
        var lost = false;
        TrialChangeKind? kind;
        if (old.Count == 0) kind = TrialChangeKind.NowRead;
        else if (current.Count == 0) kind = TrialChangeKind.CannotBeRead;
        else if (old.Any(reading => reading.Signature is null) || current.Any(reading => reading.Signature is null))
        {
            _incomplete = true;
            return null;
        }
        else (kind, lost) = Compare(old, current);
        if (kind is not { } found) return null;
        var key = item.Word.Normalize(NormalizationForm.FormC);
        // A word with several cases is counted once, by its most serious change.
        if (!_changes.TryGetValue(key, out var held) || found < held.Kind)
            _changes[key] = new(key, found, old, current);
        return lost ? found : null;
    }

    private (TrialChangeKind? Kind, bool Lost) Compare(IReadOnlyList<ParseAnalysis> old, IReadOnlyList<ParseAnalysis> current)
    {
        var oldSignatures = old.Select(reading => reading.Signature!).ToArray();
        var currentSignatures = current.Select(reading => reading.Signature!).ToArray();
        var oldIds = oldSignatures.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        var currentIds = currentSignatures.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        if (oldIds.SetEquals(currentIds)) return (null, false);
        var (lost, featureOnly) = LostReadingPairing.Split(oldSignatures, currentSignatures);
        var fewer = currentIds.Count < oldIds.Count;
        // A reading that only a merge of entries or senses took away left its duplicate behind.
        if (lost.Count > 0 && !merges.IsEmpty &&
            LostReadingPairing.Split(oldSignatures, currentSignatures, merges).Lost.Count == 0)
            return fewer ? (TrialChangeKind.DuplicateGone, true) : (null, false);
        if (lost.Count > 0) return (LostReadingKinds.Of(lost, currentSignatures), true);
        if (currentIds.Count > oldIds.Count) return (TrialChangeKind.SecondReadingAdded, false);
        if (fewer) return (TrialChangeKind.DuplicateGone, true);
        // Readings that came back with other feature values keep their entries and senses.
        return featureOnly.Count > 0 ? (TrialChangeKind.OtherGrammar, true) : (null, false);
    }

    /// <summary>The facts to store: each kind's words, and the words behind the gate's holds.</summary>
    /// <param name="expectedLosses">The lost words the Trial's declarations name.</param>
    /// <param name="questions">The words each hold asks about.</param>
    internal TrialChangeFacts Facts(IReadOnlyCollection<string> expectedLosses,
        IEnumerable<(TrialHoldKind Hold, int Cause, IReadOnlyList<string> Words)> questions)
    {
        var expected = expectedLosses.Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
        var kinds = _changes.Values.GroupBy(change => change.Kind).OrderBy(group => group.Key)
            .Select(group => new TrialKindCount(group.Key, Group(group.Select(change => change.Word)),
                group.Key == TrialChangeKind.CannotBeRead ? group.Count(change => expected.Contains(change.Word)) : null))
            .ToArray();
        return new TrialChangeFacts(kinds, questions
            .Select(question => new TrialQuestionWords(question.Hold, question.Cause, Group(question.Words))).ToArray())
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
        return new TrialWordGroup(distinct.Length, uses is null ? null : distinct.Sum(item => item.Uses!.Value), top);
    }

    private long? UsesOf(string word) =>
        uses is null ? null : uses.GetValueOrDefault(word.Normalize(NormalizationForm.FormD));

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
