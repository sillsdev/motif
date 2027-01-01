using System.Text;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Hydrates missing parse-index entries in memory from matching saved <c>Assessment</c> (<c>WordLayers</c>) rows.
/// Never writes spanless Assessment rows into <c>*.v11.gz</c>, and fails closed when any matching invariant cannot be verified.
/// </summary>
internal static class SavedAssessmentReadings
{
    /// <summary>
    /// Reads saved Assessment rows for <paramref name="missing"/> words on <paramref name="grammarDigest"/> and <paramref name="grammarPath"/>
    /// that match <paramref name="builder"/>'s effective parser key and work limits.
    /// Returns an empty dictionary when the project has no store, <c>HC_RSL</c> is set, or matching invariants cannot be verified.
    /// </summary>
    internal static IReadOnlyDictionary<string, IndexedWord> Read(
        string? projectPath,
        string grammarPath,
        string grammarDigest,
        IReadOnlyList<string> missing,
        IRealizesIndexBuilder builder,
        bool includeTransient = false)
    {
        var found = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        if (missing.Count == 0 || string.IsNullOrWhiteSpace(projectPath)) return found;

        // Fail closed when HC_RSL is set: BatchInvocationEvidence does not record HC_RSL.
        if (PanGlossIndexBuilder.HasParseSettingEnvironment()) return found;

        // Fail closed when the builder cannot report its effective parser key or work limits.
        var parserKey = builder.ParserKeyFor(grammarPath);
        var limits = builder.Limits;
        if (string.IsNullOrWhiteSpace(parserKey) || limits is null) return found;

        var absent = CommandOutcome<Dictionary<string, IndexedWord>>.Success(found);
        ProjectStoreCommand.ReadExisting(projectPath, absent, (database, _) =>
        {
            var repository = new AssessmentRepository(database);
            var runs = repository.ListByGrammar(grammarDigest, parserKey, PanGlossInterfaceVersions.GrammarDigestSemantics);
            foreach (var (word, answer) in ReadFromAssessments(
                repository, runs, grammarDigest, parserKey, limits, missing, includeTransient))
                found[word] = answer;
            return CommandOutcome<Dictionary<string, IndexedWord>>.Success(found);
        });

        return found;
    }

    /// <summary>
    /// Reads matching rows for <paramref name="missing"/> words from the ordered <paramref name="candidateAssessmentIds"/>,
    /// enforcing every fail-closed header and work-limit invariant. Skips IDs already in <paramref name="visitedIds"/>
    /// (and records each visited ID) so callers composing multiple sources never scan an Assessment twice.
    /// </summary>
    internal static IReadOnlyDictionary<string, IndexedWord> ReadFromAssessments(
        AssessmentRepository repository,
        IReadOnlyList<string> candidateAssessmentIds,
        string grammarDigest,
        string parserKey,
        ParseLimitsUsed limits,
        IReadOnlyList<string> missing,
        bool includeTransient,
        HashSet<string>? visitedIds = null)
    {
        var found = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        if (missing.Count == 0 || candidateAssessmentIds.Count == 0) return found;

        var wantedKeys = missing.Select(WordTypeKey.Of).ToHashSet(StringComparer.Ordinal);
        if (wantedKeys.Count == 0) return found;

        var bestRank = new Dictionary<string, int>(StringComparer.Ordinal);
        var settled = 0;
        foreach (var id in candidateAssessmentIds)
        {
            if (settled == wantedKeys.Count) break;
            if (visitedIds is not null && !visitedIds.Add(id)) continue;
            if (repository.GetHeader(id) is not { } header) continue;
            var invocation = header.Invocation;
            if (invocation is null) continue;

            // Belt-and-suspenders verification of grammar digest, semantics, and effective parser key.
            if (!string.Equals(invocation.GrammarDigest, grammarDigest, StringComparison.Ordinal) ||
                !string.Equals(invocation.GrammarDigestSemantics, PanGlossInterfaceVersions.GrammarDigestSemantics, StringComparison.Ordinal) ||
                !string.Equals(invocation.ExecutableBytesSha256, parserKey, StringComparison.Ordinal))
                continue;

            // Skip runs whose grammar warnings indicate an incomplete search.
            if (BatchInvocationEvidence.UnsupportedGrammarWarnings(invocation.GrammarWarningLines).Length > 0)
                continue;

            // First-pass work limit must match on both the assessment scope and the batch invocation.
            var expectedFirstWork = limits.Work.Work;
            if (GrammarProgressCommand.ReadLimits(header).Work != expectedFirstWork ||
                invocation.PerWordParserWorkLimit.Work != expectedFirstWork)
                continue;

            // Unbounded time retries may settle words past the first-pass limit.
            if (invocation.StoppedWordRetry is { SecondPassWorkLimit: null })
                continue;

            // Second-pass work limit must match when the run executed a second pass.
            var expectedSecondWork = limits.SecondPass?.Work.Work;
            if (invocation.SecondPassWorkLimit is { } runSecond && runSecond.Work != expectedSecondWork)
                continue;

            var selectionKeys = header.Selection.Words
                .Select(WordTypeKey.Of)
                .ToHashSet(StringComparer.Ordinal);
            if (selectionKeys.Count == 0) continue;

            var queryWords = BuildQueryWords(missing, wantedKeys, header.Selection.Words, bestRank);
            if (queryWords.Length == 0) continue;

            foreach (var batch in repository.ReadWordBatches(header.AssessmentId, queryWords))
            {
                foreach (var word in batch)
                {
                    var key = WordTypeKey.Of(word.Word);
                    if (!wantedKeys.Contains(key)) continue;

                    // Include both selected words and their lowercase-pass twins (LowercaseOf != null).
                    var inSelection = selectionKeys.Contains(key) ||
                        (word.LowercaseOf is { } origin && selectionKeys.Contains(WordTypeKey.Of(origin)));
                    if (!inSelection) continue;

                    if (bestRank.TryGetValue(key, out var existingRank) && existingRank == 0) continue;

                    var mapped = TryMapWord(word, limits.SecondPass is not null && invocation.SecondPassWorkLimit is null,
                        includeTransient, out var rank);
                    if (mapped is null) continue;
                    if (bestRank.TryGetValue(key, out existingRank) && existingRank <= rank) continue;

                    found[key] = mapped;
                    bestRank[key] = rank;
                    if (rank == 0) settled++;
                }
            }
        }

        return found;
    }

    /// <summary>Deduplicated lookup forms: NFD, NFC, and the run's spelling.</summary>
    private static string[] BuildQueryWords(
        IReadOnlyList<string> missing,
        HashSet<string> wantedKeys,
        IReadOnlyList<string> selectionWords,
        Dictionary<string, int> bestRank)
    {
        var query = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in missing)
        {
            var key = WordTypeKey.Of(word);
            if (bestRank.TryGetValue(key, out var rank) && rank == 0) continue;
            query.Add(key);
            var nfc = key.Normalize(NormalizationForm.FormC);
            if (!string.Equals(nfc, key, StringComparison.Ordinal)) query.Add(nfc);
        }
        if (query.Count == 0) return [];
        foreach (var selected in selectionWords)
        {
            var key = WordTypeKey.Of(selected);
            if (!wantedKeys.Contains(key)) continue;
            if (bestRank.TryGetValue(key, out var rank) && rank == 0) continue;
            query.Add(selected);
        }
        return [.. query];
    }

    /// <summary>Maps an <see cref="AssessedWord"/> to a spanless <see cref="IndexedWord"/>, or null.</summary>
    private static IndexedWord? TryMapWord(AssessedWord word, bool missingSecondPass, bool includeTransient, out int rank)
    {
        rank = int.MaxValue;
        if (word.Morphology is not { } evidence) return null;
        if (evidence.Refusal is not null || evidence.Unavailable.Count > 0) return null;

        // Invalid shape is always settled (unsegmentable), even though Outcome is "skipped".
        if (evidence.InvalidShape)
        {
            rank = 0;
            return new IndexedWord(IndexedStatus.Unsegmentable, []) { FromAssessment = true };
        }

        // Plain skipped rows without invalid shape carry no parse result.
        if (string.Equals(word.Outcome, WordOutcome.Skipped.ToStoredOutcome(), StringComparison.Ordinal))
            return null;

        // Check stopped outcomes before IsIncomplete: AssessmentMaterial sets IsIncomplete on all stopped rows.
        var isMemoryCapped = evidence.MemoryCapped ||
            string.Equals(word.Outcome, WordOutcome.MemoryCapped.ToStoredOutcome(), StringComparison.Ordinal);
        var isTimedOut = evidence.TimedOut ||
            string.Equals(word.Outcome, WordOutcome.TimedOut.ToStoredOutcome(), StringComparison.Ordinal);
        var isCapped = evidence.Capped ||
            string.Equals(word.Outcome, WordOutcome.Capped.ToStoredOutcome(), StringComparison.Ordinal);

        if (isMemoryCapped)
        {
            if (!includeTransient) return null;
            rank = 1;
            return MapAnalyses(evidence, IndexedStatus.MemoryCapped, isTransient: true);
        }

        if (isTimedOut)
        {
            if (!includeTransient) return null;
            rank = 1;
            return MapAnalyses(evidence, isCapped ? IndexedStatus.CappedAndTimedOut : IndexedStatus.TimedOut, isTransient: true);
        }

        if (isCapped)
        {
            // DepthCapped ignores work/time limits; work-limit caps need a matching second pass.
            if (!evidence.DepthCapped && missingSecondPass)
            {
                if (!includeTransient) return null;
                rank = 1;
                return MapAnalyses(evidence, IndexedStatus.Capped, isTransient: true);
            }
            rank = 0;
            return MapAnalyses(evidence, IndexedStatus.Capped);
        }

        if (word.IsIncomplete) return null;

        // Screened rows rely on PanGloss's sound screen (no false negatives).
        if (evidence.Screened)
        {
            rank = 0;
            return MapAnalyses(evidence, IndexedStatus.Ok);
        }

        if (string.Equals(word.Outcome, WordOutcome.Analysed.ToStoredOutcome(), StringComparison.Ordinal) ||
            string.Equals(word.Outcome, WordOutcome.NoAnalysis.ToStoredOutcome(), StringComparison.Ordinal))
        {
            rank = 0;
            return MapAnalyses(evidence, IndexedStatus.Ok);
        }

        return null;
    }

    private static IndexedWord MapAnalyses(ParseWordEvidence evidence, IndexedStatus status, bool isTransient = false)
    {
        var refused = evidence.RefusedListedStemGuesses is { Count: > 0 } stems
            ? stems.Select(item => item.Guess).Where(guess => !string.IsNullOrEmpty(guess)).Distinct(StringComparer.Ordinal).ToArray()
            : null;
        if (evidence.Analyses.Count == 0)
            return new IndexedWord(status, [], refused is { Length: > 0 } ? refused : null)
            {
                FromAssessment = true,
                IsTransient = isTransient,
            };

        var pool = new IndexPool();
        var analyses = new IndexedAnalysis[evidence.Analyses.Count];
        for (var i = 0; i < evidence.Analyses.Count; i++)
        {
            var analysis = evidence.Analyses[i];
            var morphs = new IndexedMorph[analysis.Morphs.Count];
            for (var m = 0; m < analysis.Morphs.Count; m++)
                morphs[m] = ToIndexedMorph(analysis.Morphs[m], pool);

            IReadOnlyList<IReadOnlyList<IndexedMorph>>? occurrences = null;
            if (analysis.Occurrences is { } occ)
                occurrences = [.. occ.Select(list => (IReadOnlyList<IndexedMorph>)[.. list.Select(morph => ToIndexedMorph(morph, pool))])];

            analyses[i] = new IndexedAnalysis(morphs, Occurrences: occurrences,
                SplitOfListedEntry: pool.Text(analysis.SplitOfListedEntry));
        }

        return new IndexedWord(status, analyses, refused is { Length: > 0 } ? refused : null)
        {
            FromAssessment = true,
            IsTransient = isTransient,
        };
    }

    private static IndexedMorph ToIndexedMorph(ParseMorph morph, IndexPool pool) =>
        pool.Morph(new IndexedMorph(
            pool.Text(morph.Form ?? ""),
            pool.Text(morph.Msa ?? ""),
            Runs: null,
            Reason: RealizesReasons.SpansAbsent,
            InflType: pool.Text(morph.InflType),
            GuessedString: pool.Text(morph.GuessedString)));
}
