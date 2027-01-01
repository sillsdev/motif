using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// The words a Trial's After side takes instead of parsing them: from the same Proposal's latest completed Trial, then
/// from its own Before side, each only when the candidate is the same grammar under the same parser and limits. Before
/// runs over another file than the Baseline's give their words only after a sample of them agrees.
/// </summary>
internal static class TrialStoredParses
{
    /// <param name="EarlierJobId">The earlier Trial looked at; null when there was none.</param>
    /// <param name="EarlierUnreadable">The earlier Trial's words could not be read.</param>
    internal sealed record Found(string? EarlierJobId, StoredParses Parses, bool EarlierUnreadable)
    {
        /// <summary>What the Trial's record says it took, read after the parse; null when there is nothing to say.</summary>
        internal TrialTakenOver? TakenOver(string fwDataPath)
        {
            if (Parses.Taken == 0 && Parses.Compared == 0 && !EarlierUnreadable && Parses.TooFewCompared is null) return null;
            var source = EarlierUnreadable || Parses.OffersEarlierTrial ? EarlierJobId : null;
            return new TrialTakenOver(Parses.Taken, source, Parses.Compared, Parses.Differences)
            {
                SourceUnreadable = EarlierUnreadable,
                WordsFromBefore = Parses.TakenFromBefore,
                NotTakenReason = Parses.TooFewCompared,
                WrongBaselineWords = Parses.WrongBeforeWords.Count == 0 ? null : Parses.WrongBeforeWords,
                Warning = WrongRowsWarning(Parses.WrongBeforeWords, fwDataPath),
            };
        }

        private const int NamedWrongWords = 10;

        private static string? WrongRowsWarning(IReadOnlyList<string> words, string fwDataPath)
        {
            if (words.Count == 0) return null;
            var more = words.Count - NamedWrongWords;
            return $"{words.Count:N0} stored Baseline result(s) disagree with a fresh parse: " +
                string.Join(", ", words.Take(NamedWrongWords)) + (more > 0 ? $" and {more:N0} more" : "") +
                ". The next Trial or assess parses the Baseline words those runs gave again by itself; to do it now, " +
                $"run `motif assess \"{fwDataPath}\" --all-wordforms`.";
        }
    }

    /// <summary>Null when nothing qualifies, which includes a candidate the parser cannot name by digest.</summary>
    /// <param name="wanted">The words this Trial parses; no other stored row is read.</param>
    /// <param name="before">The headers of this Trial's Before Assessments.</param>
    /// <param name="baselineDigest">
    /// The parser's digest of the file at <paramref name="baselinePath"/>, asked only when a Before word could stand in.
    /// </param>
    internal static async Task<Found?> FindAsync(MotifDatabase database, string jobId, string proposalId,
        AssessmentScope.Words scope, IReadOnlySet<string> wanted, string grammarPath, string parserPath,
        Func<Task<string?>> grammarDigest, IReadOnlyList<AssessmentRecord> before, string baselinePath,
        Func<Task<string?>> baselineDigest, BaselineSemanticIdentity baseline, CancellationToken cancellationToken)
    {
        var earlier = LatestCompleted(database, jobId, proposalId);
        if (earlier is null && before.Count == 0) return null;
        if (!File.Exists(grammarPath) || !File.Exists(parserPath)) return null;
        var version = new PanGlossInvoker(parserPath).ReadExecutableVersion();
        if (version is null) return null;
        var parser = ListedStemGuesses.ParserKeyFor(database.Project.FullFwDataPath, parserPath);
        var limits = new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit) { SecondPass = scope.SecondPass };
        bool Serves(BatchInvocationEvidence run) => StoredParseRules.HeaderRefusal(ReuseInvocationFacts.Of(run),
            parser, version, GrammarExportFormats.ForPath(grammarPath), scope.Collect, limits, null,
            wordByWord: true) is null;
        var rejected = RejectedBeforeRuns.Read(database, baseline);
        var usable = before.Where(header => header.Invocation is { } run && !rejected.Contains(run.InvocationId) &&
            Serves(run)).ToArray();
        var sameBytes = SameSource(usable, baselinePath).Select(header => header.AssessmentId).ToArray();
        var otherBytes = usable.Select(header => header.AssessmentId).Except(sameBytes, StringComparer.Ordinal).ToArray();
        if (earlier is null && usable.Length == 0) return null;
        if (await grammarDigest().ConfigureAwait(false) is not { } digest) return null;

        var assessments = new AssessmentRepository(database);
        var unread = new HashSet<string>(wanted, StringComparer.Ordinal);
        IEnumerable<(AssessedWord, BatchInvocationEvidence)> Settled(IEnumerable<string> ids,
            Func<BatchInvocationEvidence, bool> sameGrammar)
        {
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (assessments.GetHeader(id)?.Invocation is not { } run || !sameGrammar(run) || !Serves(run))
                    continue;
                // The Coverage and Correctness records hold the same words, so a word is read from one of them.
                foreach (var word in assessments.StreamMorphology(id, unread))
                    if (word.Morphology is { } morphology &&
                        !ParseEnding.Of(word.Outcome, morphology).Stopped &&
                        StoredParseRules.WordServes(run, limits, morphology.ElapsedMs, word.ParserWork))
                    {
                        unread.Remove(word.Word);
                        yield return (word, run);
                    }
            }
        }

        void Reject(IReadOnlyCollection<string> runs) => RejectedBeforeRuns.Reject(database, runs, baseline);
        var stored = new StoredParses(digest, earlier?.JobId, []) { Seed = jobId, OnWrongRuns = Reject };
        var unreadable = false;
        if (earlier is { } trial)
        {
            try
            {
                stored = new StoredParses(digest, trial.JobId,
                    Settled(JsonSerializer.Deserialize<string[]>(trial.AssessmentIds) ?? [], run =>
                        run.GrammarDigest == digest &&
                        run.GrammarDigestSemantics == PanGlossInterfaceVersions.GrammarDigestSemantics))
                { Seed = jobId, OnWrongRuns = Reject };
            }
            // A source that cannot be read gives nothing; the words are parsed, and every rerun does the same.
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                unreadable = true;
                unread = new HashSet<string>(wanted, StringComparer.Ordinal);
            }
        }
        // A Before record names no digest, so the parser names the Baseline file; rows from other bytes are sampled.
        if (usable.Length > 0 && !wanted.All(stored.Offers) &&
            await baselineDigest().ConfigureAwait(false) == digest)
        {
            try
            {
                stored.AddFromBefore(Settled(sameBytes, _ => true));
                // A run over another file that names its grammar must name this one.
                stored.AddFromOtherFile(Settled(otherBytes, run => run.GrammarDigest is null ||
                    run.GrammarDigestSemantics != PanGlossInterfaceVersions.GrammarDigestSemantics ||
                    run.GrammarDigest == digest));
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                // The words are parsed instead.
            }
        }
        stored.BatchRunsAnyway = !wanted.All(stored.Offers);
        return stored.Offered == 0 && !unreadable ? null : new Found(earlier?.JobId, stored, unreadable);
    }

    // The records whose source is byte for byte the Baseline file the digest is read from.
    private static IEnumerable<AssessmentRecord> SameSource(IReadOnlyList<AssessmentRecord> records, string path)
    {
        var parsed = records.Where(record => record.Invocation is not null).ToArray();
        if (parsed.Length == 0 || !File.Exists(path)) return [];
        var source = BatchInvocationEvidence.DigestSource(path);
        return parsed.Where(record => record.Invocation!.SourceBytesSha256 == source);
    }

    private static (string JobId, string AssessmentIds)? LatestCompleted(MotifDatabase database,
        string jobId, string proposalId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        // A failed or cancelled Trial left no result to take; its own kept rows serve its resume.
        command.CommandText = """
            SELECT JobId, json_extract(ResultJson, '$.assessmentIds')
            FROM Jobs JOIN JobPayloads USING (JobId)
            WHERE Kind = 'trial' AND Status = 'completed' AND JobId <> $job
              AND TrialProposalId = $proposal
              AND CASE WHEN json_valid(ResultJson) THEN json_type(ResultJson, '$.assessmentIds') = 'array' END
            ORDER BY CreatedUtc DESC, JobId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$job", jobId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }
}
