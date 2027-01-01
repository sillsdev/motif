using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Advisory report listing entries that have a meaning on one analysis through which no word in the saved readings
/// is read, while words are read through another analysis of the same entry lacking that meaning.
/// Informational only: never affects findings, exit codes, or Apply gates.
/// </summary>
/// <param name="Entries">Entries with unreached meanings, sorted largest-first by running words read.</param>
public sealed record UnreachedMeaningsReport(IReadOnlyList<UnreachedMeaningEntry> Entries)
{
    /// <summary>Total running words across the reported entries.</summary>
    public int TotalRunningWords => Entries.Sum(entry => entry.RunningWords);
}

/// <summary>One entry whose analysis carries meanings that no saved reading reaches.</summary>
/// <param name="EntryId">The entry's canonical GUID string.</param>
/// <param name="Headword">The entry's lexeme form or headword.</param>
/// <param name="RunningWords">Total running-word count of saved words read through <paramref name="ReachedAnalysis"/>.</param>
/// <param name="HiddenMeanings">Meanings present on <paramref name="UnreachedAnalysis"/> and absent from <paramref name="ReachedAnalysis"/>.</param>
/// <param name="UnreachedAnalysis">The analysis carrying the hidden meanings, through which zero words were read.</param>
/// <param name="ReachedAnalysis">The analysis of the same entry through which words were read and which lacks those meanings.</param>
/// <param name="ExampleWords">Up to five example words read through <paramref name="ReachedAnalysis"/>, largest-first.</param>
public sealed record UnreachedMeaningEntry(
    string EntryId,
    string Headword,
    int RunningWords,
    IReadOnlyList<string> HiddenMeanings,
    UnreachedMeaningAnalysis UnreachedAnalysis,
    UnreachedMeaningAnalysis ReachedAnalysis,
    IReadOnlyList<string> ExampleWords);

/// <summary>One grammatical analysis (MSA) of an entry and the sense glosses attached to it.</summary>
/// <param name="MsaId">The MSA's GUID string.</param>
/// <param name="Label">Human-readable label (for example, category abbreviation or morph type).</param>
/// <param name="Meanings">Distinct non-empty sense glosses attached to this MSA.</param>
public sealed record UnreachedMeaningAnalysis(
    string MsaId,
    string Label,
    IReadOnlyList<string> Meanings);

/// <summary>Input description of one lexical entry and its grammatical analyses.</summary>
/// <param name="EntryId">The entry's GUID string.</param>
/// <param name="Headword">The entry's lexeme form or headword.</param>
/// <param name="Analyses">All grammatical analyses (MSAs) belonging to this entry.</param>
public sealed record EntryAnalysisCandidate(
    string EntryId,
    string Headword,
    IReadOnlyList<UnreachedMeaningAnalysis> Analyses);

/// <summary>One saved word reading usage of an analysis (MSA) with its running-word count.</summary>
/// <param name="Word">The word form read in the saved readings.</param>
/// <param name="MsaId">The MSA GUID referenced by the reading morph.</param>
/// <param name="RunningWords">How many running words (Text occurrences) this word form represents.</param>
public sealed record SavedMsaUse(
    string Word,
    string MsaId,
    int RunningWords);

/// <summary>
/// Pure analyzer that finds entries with meanings sitting on an analysis through which no saved reading passes,
/// while words are read through another analysis of the same entry lacking those meanings. Zero parses required.
/// </summary>
public static class UnreachedMeaningsAnalyzer
{
    private const int ExamplesPerEntry = 5;

    /// <summary>Computes the advisory unreached-meanings report sorted largest-first by running words.</summary>
    public static UnreachedMeaningsReport Analyze(
        IReadOnlyList<EntryAnalysisCandidate> entries,
        IReadOnlyList<SavedMsaUse> savedUses)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(savedUses);

        var usesByMsa = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var use in savedUses)
        {
            if (string.IsNullOrWhiteSpace(use.MsaId) || string.IsNullOrWhiteSpace(use.Word)) continue;
            var key = NormalizeId(use.MsaId);
            if (!usesByMsa.TryGetValue(key, out var words))
            {
                words = new Dictionary<string, int>(StringComparer.Ordinal);
                usesByMsa[key] = words;
            }
            var wordKey = use.Word.Normalize(NormalizationForm.FormD);
            var count = Math.Max(0, use.RunningWords);
            if (!words.TryGetValue(wordKey, out var existing) || count > existing)
                words[wordKey] = count;
        }

        var findings = new List<UnreachedMeaningEntry>();
        foreach (var entry in entries)
        {
            if (entry.Analyses.Count < 2) continue;

            var analyses = entry.Analyses
                .Select(analysis => new
                {
                    Analysis = analysis,
                    Key = NormalizeId(analysis.MsaId),
                    Meanings = CanonicalMeanings(analysis.Meanings),
                })
                .ToArray();

            var unreached = analyses.Where(item => item.Meanings.Count > 0 && !usesByMsa.ContainsKey(item.Key)).ToArray();
            if (unreached.Length == 0) continue;

            var reached = analyses.Where(item => usesByMsa.ContainsKey(item.Key)).ToArray();
            if (reached.Length == 0) continue;

            foreach (var first in unreached)
            {
                foreach (var second in reached)
                {
                    if (string.Equals(first.Key, second.Key, StringComparison.Ordinal)) continue;
                    var hidden = first.Meanings
                        .Where(pair => !second.Meanings.ContainsKey(pair.Key))
                        .Select(pair => pair.Value)
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .ThenBy(text => text, StringComparer.Ordinal)
                        .ToArray();
                    if (hidden.Length == 0) continue;

                    var readWords = usesByMsa[second.Key];
                    var runningWords = readWords.Values.Sum();
                    var examples = readWords
                        .OrderByDescending(pair => pair.Value)
                        .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                        .Take(ExamplesPerEntry)
                        .Select(pair => pair.Key)
                        .ToArray();

                    findings.Add(new UnreachedMeaningEntry(
                        entry.EntryId,
                        entry.Headword,
                        runningWords,
                        hidden,
                        first.Analysis,
                        second.Analysis,
                        examples));
                }
            }
        }

        var sorted = findings
            .OrderByDescending(item => item.RunningWords)
            .ThenBy(item => item.Headword, StringComparer.Ordinal)
            .ThenBy(item => item.EntryId, StringComparer.Ordinal)
            .ThenBy(item => item.UnreachedAnalysis.MsaId, StringComparer.Ordinal)
            .ThenBy(item => item.ReachedAnalysis.MsaId, StringComparer.Ordinal)
            .ToArray();
        return new UnreachedMeaningsReport(sorted);
    }

    private static Dictionary<string, string> CanonicalMeanings(IReadOnlyList<string> meanings)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in meanings)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            var normalized = trimmed.Normalize(NormalizationForm.FormC);
            result.TryAdd(normalized, trimmed);
        }
        return result;
    }

    private static string NormalizeId(string id) =>
        Guid.TryParse(id.Trim(), out var guid) ? guid.ToString("D") : id.Trim().ToLowerInvariant();
}
