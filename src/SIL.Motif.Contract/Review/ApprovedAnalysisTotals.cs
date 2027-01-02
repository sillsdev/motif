using System.Text;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>One approved word that did not match exactly after the change.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApprovedMatchMismatch(
    [property: JsonRequired] string Word,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Uses,
    [property: JsonRequired] int BeforeReadings,
    [property: JsonRequired] int AfterReadings,
    [property: JsonRequired] bool RootMatchedAfter);

/// <summary>Before and after approved-analysis match totals for a single authority source.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApprovedAuthorityTotals(
    [property: JsonRequired] int TotalWords,
    [property: JsonRequired] int BeforeExactMatched,
    [property: JsonRequired] int AfterExactMatched,
    [property: JsonRequired] int BeforeRootMatched,
    [property: JsonRequired] int AfterRootMatched,
    [property: JsonRequired] int BeforeParsedWords,
    [property: JsonRequired] int AfterParsedWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BeforeMeanReadings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AfterMeanReadings,
    [property: JsonRequired] int MismatchedAfterWords,
    [property: JsonRequired] IReadOnlyList<ApprovedMatchMismatch> TopMismatches)
{
    /// <summary>Maximum mismatches kept on a saved Trial report.</summary>
    public const int ReportMismatchesKept = 5;

    /// <summary>Maximum mismatches kept on a check response.</summary>
    public const int CheckMismatchesKept = 100;
}

/// <summary>Approved-analysis match totals split strictly between person and agent authorities.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApprovedAnalysisSummary(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovedAuthorityTotals? Person,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovedAuthorityTotals? Agent);

/// <summary>
/// Single-pass accumulator tracking exact-match, root-match, and mean reading density for approved analyses,
/// keeping <see cref="ReferenceAuthority.Human"/> and <see cref="ReferenceAuthority.SourceValidated"/> separate.
/// </summary>
public sealed class ApprovedAnalysisAccumulator
{
    private readonly Func<ApprovedMorph, string?> _resolveEntryId;
    private readonly Func<ParseAnalysis, ApprovedMorphology, bool> _exactMatch;
    private readonly int _mismatchesKept;
    private readonly AuthorityBucket _person = new();
    private readonly AuthorityBucket _agent = new();

    public ApprovedAnalysisAccumulator(
        Func<ApprovedMorph, string?> resolveEntryId,
        Func<ParseAnalysis, ApprovedMorphology, bool> exactMatch,
        int mismatchesKept = ApprovedAuthorityTotals.ReportMismatchesKept)
    {
        _resolveEntryId = resolveEntryId ?? throw new ArgumentNullException(nameof(resolveEntryId));
        _exactMatch = exactMatch ?? throw new ArgumentNullException(nameof(exactMatch));
        _mismatchesKept = Math.Max(0, mismatchesKept);
    }

    /// <summary>Records one word's approved assertions and before/after parse evidence.</summary>
    public void Add(
        string word,
        IReadOnlyList<ReviewAssertion> assertions,
        ParseWordEvidence? before,
        ParseWordEvidence? after,
        Func<ParseAnalysis, ReadingSignature?>? signatureOfBefore = null,
        Func<ParseAnalysis, ReadingSignature?>? signatureOfAfter = null)
    {
        if (assertions.Count == 0) return;

        List<ApprovedMorphology>? human = null;
        List<ApprovedMorphology>? agent = null;
        foreach (var assertion in assertions)
        {
            if (!assertion.Approved || assertion.WholeWordNegative || !assertion.Eligible || assertion.Morphology is null)
                continue;
            if (assertion.Authority == ReferenceAuthority.Human)
                (human ??= []).Add(assertion.Morphology);
            else if (assertion.Authority == ReferenceAuthority.SourceValidated)
                (agent ??= []).Add(assertion.Morphology);
        }

        if (human is { Count: > 0 })
            AddBucket(_person, word, human, before, after, signatureOfBefore, signatureOfAfter);
        if (agent is { Count: > 0 })
            AddBucket(_agent, word, agent, before, after, signatureOfBefore, signatureOfAfter);
    }

    /// <summary>Produces the summary, or null when neither authority has any approved words.</summary>
    public ApprovedAnalysisSummary? Build(IReadOnlyDictionary<string, long>? usesByWordFormD)
    {
        var person = _person.Build(usesByWordFormD, _mismatchesKept);
        var agent = _agent.Build(usesByWordFormD, _mismatchesKept);
        return person is null && agent is null ? null : new ApprovedAnalysisSummary(person, agent);
    }

    private void AddBucket(
        AuthorityBucket bucket,
        string word,
        List<ApprovedMorphology> expected,
        ParseWordEvidence? before,
        ParseWordEvidence? after,
        Func<ParseAnalysis, ReadingSignature?>? signatureOfBefore,
        Func<ParseAnalysis, ReadingSignature?>? signatureOfAfter)
    {
        var expectedStems = ExpectedStemSequences(expected);
        var beforeStats = MeasureSide(before, expected, expectedStems, signatureOfBefore);
        var afterStats = MeasureSide(after, expected, expectedStems, signatureOfAfter);

        bucket.TotalWords++;
        if (beforeStats.ExactMatched) bucket.BeforeExactMatched++;
        if (afterStats.ExactMatched) bucket.AfterExactMatched++;
        if (beforeStats.RootMatched) bucket.BeforeRootMatched++;
        if (afterStats.RootMatched) bucket.AfterRootMatched++;
        if (beforeStats.Readings > 0)
        {
            bucket.BeforeParsedWords++;
            bucket.BeforeReadingsSum += beforeStats.Readings;
        }
        if (afterStats.Readings > 0)
        {
            bucket.AfterParsedWords++;
            bucket.AfterReadingsSum += afterStats.Readings;
        }
        if (!afterStats.ExactMatched)
        {
            bucket.MismatchedAfterWords++;
            bucket.Mismatches.Add(new PendingMismatch(word, beforeStats.Readings, afterStats.Readings, afterStats.RootMatched));
        }
    }

    private (bool ExactMatched, bool RootMatched, int Readings) MeasureSide(
        ParseWordEvidence? evidence,
        List<ApprovedMorphology> expected,
        List<string[]> expectedStems,
        Func<ParseAnalysis, ReadingSignature?>? signatureOf)
    {
        if (evidence is null || evidence.InvalidShape || evidence.Refusal is not null || evidence.Analyses.Count == 0)
            return (false, false, 0);

        var exactMatched = false;
        var rootMatched = false;
        foreach (var analysis in evidence.Analyses)
        {
            if (!exactMatched && expected.Any(exp => _exactMatch(analysis, exp)))
                exactMatched = true;
            if (!rootMatched && expectedStems.Count > 0)
            {
                var sig = analysis.Signature ?? signatureOf?.Invoke(analysis);
                if (sig is not null && MatchesAnyStemSequence(sig, expectedStems))
                    rootMatched = true;
            }
            if (exactMatched && rootMatched)
                break;
        }
        return (exactMatched, rootMatched, evidence.Analyses.Count);
    }

    private List<string[]> ExpectedStemSequences(List<ApprovedMorphology> expected)
    {
        var sequences = new List<string[]>();
        foreach (var item in expected)
        {
            var resolved = new List<string>();
            var anyResolved = false;
            foreach (var morph in item.Morphs)
            {
                var entryId = _resolveEntryId(morph);
                if (!string.IsNullOrEmpty(entryId))
                {
                    anyResolved = true;
                    resolved.Add(entryId);
                }
            }
            if (anyResolved)
                sequences.Add(resolved.ToArray());
        }
        return sequences;
    }

    private static bool MatchesAnyStemSequence(ReadingSignature signature, List<string[]> expectedStems)
    {
        var stems = new List<string>();
        foreach (var morpheme in signature.Morphemes)
        {
            if (morpheme.IsStem && !string.IsNullOrEmpty(morpheme.EntryId))
                stems.Add(morpheme.EntryId);
        }
        if (stems.Count == 0) return false;
        foreach (var candidate in expectedStems)
        {
            if (candidate.Length != stems.Count) continue;
            var same = true;
            for (var i = 0; i < candidate.Length; i++)
            {
                if (!string.Equals(candidate[i], stems[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
            if (same) return true;
        }
        return false;
    }

    private sealed record PendingMismatch(string Word, int BeforeReadings, int AfterReadings, bool RootMatchedAfter);

    private sealed class AuthorityBucket
    {
        public int TotalWords;
        public int BeforeExactMatched;
        public int AfterExactMatched;
        public int BeforeRootMatched;
        public int AfterRootMatched;
        public int BeforeParsedWords;
        public int AfterParsedWords;
        public long BeforeReadingsSum;
        public long AfterReadingsSum;
        public int MismatchedAfterWords;
        public List<PendingMismatch> Mismatches { get; } = [];

        public ApprovedAuthorityTotals? Build(IReadOnlyDictionary<string, long>? usesByWordFormD, int keep)
        {
            if (TotalWords == 0) return null;

            double? beforeMean = BeforeParsedWords == 0 ? null : Math.Round((double)BeforeReadingsSum / BeforeParsedWords, 2);
            double? afterMean = AfterParsedWords == 0 ? null : Math.Round((double)AfterReadingsSum / AfterParsedWords, 2);

            var top = Mismatches
                .Select(item =>
                {
                    long? uses = null;
                    if (usesByWordFormD is not null)
                    {
                        var key = item.Word.IsNormalized(NormalizationForm.FormD)
                            ? item.Word : item.Word.Normalize(NormalizationForm.FormD);
                        if (usesByWordFormD.TryGetValue(key, out var found))
                            uses = found;
                    }
                    var displayWord = item.Word.IsNormalized(NormalizationForm.FormC)
                        ? item.Word : item.Word.Normalize(NormalizationForm.FormC);
                    return new ApprovedMatchMismatch(displayWord, uses, item.BeforeReadings, item.AfterReadings, item.RootMatchedAfter);
                })
                .OrderByDescending(item => item.Uses ?? -1L)
                .ThenBy(item => item.Word, StringComparer.Ordinal)
                .Take(keep)
                .ToArray();

            return new ApprovedAuthorityTotals(
                TotalWords,
                BeforeExactMatched,
                AfterExactMatched,
                BeforeRootMatched,
                AfterRootMatched,
                BeforeParsedWords,
                AfterParsedWords,
                beforeMean,
                afterMean,
                MismatchedAfterWords,
                top);
        }
    }
}
