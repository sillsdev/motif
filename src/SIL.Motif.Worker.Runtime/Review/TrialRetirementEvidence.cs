using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Retains, for the words the author waived, every Reading copy a case stopped emitting. The word-level waiver names
/// spellings; these rows name the canonical Readings and copy counts behind them, so a consumer can tell the planned
/// retirement from losing a different Reading or a different multiplicity.
/// </summary>
internal sealed class TrialRetirementEvidence(IEnumerable<string> waivedWords)
{
    private readonly HashSet<string> _waived = waivedWords.Select(Key).ToHashSet(StringComparer.Ordinal);
    private readonly HashSet<string> _measured = new(StringComparer.Ordinal);
    private readonly HashSet<string> _limitations = new(StringComparer.Ordinal);
    private readonly List<TrialLostReading> _rows = [];
    private readonly Dictionary<string, int> _wordCases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _wordLimitations = new(StringComparer.Ordinal);
    private long _cases;

    private static string Key(string word) => word.Normalize(NormalizationForm.FormC);

    /// <summary>Records the retirement of one planned case; cases of unwaived words are ignored.</summary>
    internal void Add(ReviewCaseDelta item, ParseWordEvidence? before, ParseWordEvidence? after)
    {
        var word = Key(item.Word);
        if (!_waived.Contains(word)) return;
        _measured.Add(word);
        _cases++;
        _wordCases[word] = _wordCases.GetValueOrDefault(word) + 1;
        void Limit(string code)
        {
            _limitations.Add(code);
            if (!_wordLimitations.TryGetValue(word, out var own)) _wordLimitations[word] = own = new HashSet<string>(StringComparer.Ordinal);
            own.Add(code);
        }
        if (!Measured(item.Before) || !Measured(item.After)) { Limit("case-incomplete"); return; }
        var old = Readings(item.Before, before, item.Word);
        var current = Readings(item.After, after, item.Word);
        if (old.Any(reading => reading.Signature is null) || current.Any(reading => reading.Signature is null))
        {
            Limit("reading-signature-unavailable");
            return;
        }
        var remaining = current.Count(reading => TrialReviewEvidence.Acceptance(TrialReviewEvidence.MorphemeAcceptance(reading)) ==
            ReadingAcceptance.LexiconBacked);
        var left = current.Select(reading => reading.Signature!.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var sample in old.Where(reading => !left.Contains(reading.Signature!.Id))
                     .OrderBy(reading => reading.Signature!.Id, StringComparer.Ordinal))
        {
            var confirmed = item.Assertions.Where(assertion => assertion.Eligible && !assertion.WholeWordNegative &&
                assertion.Morphology is not null && item.ReadingLosses.Any(loss => loss.AssertionIds.Contains(assertion.Id)) &&
                AnalysisMorphologyMatcher.Matches(sample, assertion.Morphology)).ToArray();
            _rows.Add(new TrialLostReading(item.Word, item.CaseKey, sample.Signature!.Id, confirmed.Any(a => a.Approved),
                confirmed.Any(a => !a.Approved), confirmed.Select(a => a.Id).Order(StringComparer.Ordinal).ToArray())
            { Signature = sample.Signature, Count = 1, RemainingReadingCount = remaining });
        }
    }

    /// <summary>How many planned cases of this spelling were measured; 0 when none was.</summary>
    internal int CasesOf(string word) => _wordCases.GetValueOrDefault(Key(word));

    /// <summary>Why this spelling's retirement rows cannot be relied on; empty when they can.</summary>
    internal IReadOnlyCollection<string> LimitationsOf(string word) =>
        _wordLimitations.TryGetValue(Key(word), out var own) ? own : [];

    internal IReadOnlyList<TrialLostReading> Rows => _rows.OrderBy(row => Key(row.Word), StringComparer.Ordinal)
        .ThenBy(row => row.CaseKey, StringComparer.Ordinal).ThenBy(row => row.ReadingIdentity, StringComparer.Ordinal).ToArray();

    /// <summary>Null when nothing was waived; otherwise complete only when every waived word was measured and every Reading identified.</summary>
    internal TrialRetirementAttestation? Attestation(string reportDigest)
    {
        if (_waived.Count == 0) return null;
        var limitations = new HashSet<string>(_limitations, StringComparer.Ordinal);
        if (_waived.Any(word => !_measured.Contains(word))) limitations.Add("waived-word-not-measured");
        var unresolved = _waived.Order(StringComparer.Ordinal).Select(word => !_measured.Contains(word)
                ? word + "\tnot-measured: the Trial produced no case of this spelling (it was outside the Trial's words, or the Trial stopped first)"
                : LimitationsOf(word).Count > 0 ? word + "\tincomplete-evidence: " + string.Join(", ", LimitationsOf(word).Order(StringComparer.Ordinal))
                : null).OfType<string>().ToArray();
        return new TrialRetirementAttestation(reportDigest, limitations.Count == 0,
            _waived.Order(StringComparer.Ordinal).ToArray(), _cases, _rows.Sum(row => row.Count!.Value), _rows.Count,
            limitations.Order(StringComparer.Ordinal).ToArray()) { UnresolvedWords = unresolved.Length == 0 ? null : unresolved };
    }

    private static bool Measured(ReviewCaseSideFacts side) => side.Completion == Completion.Complete || side.Parsed == false;

    private static IReadOnlyList<ParseAnalysis> Readings(ReviewCaseSideFacts side, ParseWordEvidence? evidence, string word) =>
        side.Completion == Completion.Complete ? ReviewCaseClassifier.Observe(evidence, word).Readings : [];
}

/// <summary>
/// Counts distinct spellings that lost at least one reading (excluding pure sense-only widenings)
/// and still emitted at least one reading after the change. Advisory only; never a hold.
/// </summary>
internal sealed class TrialPartialLossCounter
{
    private readonly HashSet<string> _words = new(StringComparer.Ordinal);
    private bool _incomplete;

    private static string Key(string word) => word.Normalize(NormalizationForm.FormC);

    internal void Add(ReviewCaseDelta item, ParseWordEvidence? before, ParseWordEvidence? after)
    {
        if (item.Before.Completion != Completion.Complete || item.After.Completion != Completion.Complete) return;
        var old = ReviewCaseClassifier.Observe(before, item.Word).Readings;
        var current = ReviewCaseClassifier.Observe(after, item.Word).Readings;
        if (old.Count == 0 || current.Count == 0) return;
        if (old.Any(reading => reading.Signature is null) || current.Any(reading => reading.Signature is null))
        {
            _incomplete = true;
            return;
        }

        var oldIds = old.Select(reading => reading.Signature!.Id).ToHashSet(StringComparer.Ordinal);
        var currentIds = current.Select(reading => reading.Signature!.Id).ToHashSet(StringComparer.Ordinal);
        var retired = old.Select(reading => reading.Signature!).Where(signature => !currentIds.Contains(signature.Id))
            .OrderBy(signature => signature.Id, StringComparer.Ordinal).ToArray();
        if (retired.Length == 0) return;

        var added = current.Select(reading => reading.Signature!).Where(signature => !oldIds.Contains(signature.Id))
            .ToList();
        var hasUnpairedLoss = false;
        foreach (var lost in retired)
        {
            var at = added.FindIndex(candidate => candidate.SenseFree().Id == lost.SenseFree().Id &&
                ReadingDeltaBuilder.SensesKept(lost, candidate));
            if (at < 0)
            {
                hasUnpairedLoss = true;
                break;
            }
            added.RemoveAt(at);
        }
        if (hasUnpairedLoss) _words.Add(Key(item.Word));
    }

    internal TrialPartialLosses? Summary(IEnumerable<string> declaredWords)
    {
        if (_incomplete) return null;
        var declared = declaredWords.Select(Key).ToHashSet(StringComparer.Ordinal);
        var undeclared = _words.Count(word => !declared.Contains(word));
        return new TrialPartialLosses(_words.Count, undeclared);
    }
}
