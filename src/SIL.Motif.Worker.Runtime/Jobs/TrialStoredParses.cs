using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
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
/// from its own Before side, each only when the candidate is the same grammar under the same parser and limits. A
/// Before side parsed from an earlier save qualifies while the source file it parsed is still there unchanged.
/// </summary>
internal static class TrialStoredParses
{
    /// <param name="EarlierJobId">The earlier Trial looked at; null when there was none.</param>
    /// <param name="EarlierUnreadable">The earlier Trial's words could not be read.</param>
    internal sealed record Found(string? EarlierJobId, StoredParses Parses, bool EarlierUnreadable)
    {
        /// <summary>How many Before sources PanGloss digested to see whether their words may be taken.</summary>
        internal int Digests { get; init; }

        /// <summary>How long those digests took together.</summary>
        internal TimeSpan DigestTime { get; init; }

        /// <summary>What the Trial's record says it took, read after the parse; null when there is nothing to say.</summary>
        internal TrialTakenOver? TakenOver()
        {
            if (Parses.Taken == 0 && Parses.Compared == 0 && !EarlierUnreadable) return null;
            var source = EarlierUnreadable || Parses.OffersEarlierTrial ? EarlierJobId : null;
            return new TrialTakenOver(Parses.Taken, source, Parses.Compared, Parses.Differences)
            {
                SourceUnreadable = EarlierUnreadable,
                WordsFromBefore = Parses.TakenFromBefore,
                WordsFromEarlierSave = Parses.TakenFromEarlierSave,
            };
        }
    }

    /// <summary>Null when nothing qualifies, which includes a candidate the parser cannot name by digest.</summary>
    /// <param name="wanted">The words this Trial parses; no other stored row is read.</param>
    /// <param name="before">The headers of this Trial's Before Assessments.</param>
    /// <param name="sourceDigest">
    /// The parser's digest of a Before source file, asked once per source and only when one of its words is wanted.
    /// </param>
    internal static async Task<Found?> FindAsync(MotifDatabase database, string jobId, string proposalId,
        AssessmentScope.Words scope, IReadOnlySet<string> wanted, string grammarPath, string parserPath,
        Func<Task<string?>> grammarDigest, IReadOnlyList<AssessmentRecord> before, string baselinePath,
        Func<string, Task<string?>> sourceDigest, CancellationToken cancellationToken)
    {
        var earlier = LatestCompleted(database, jobId, proposalId);
        if (earlier is null && before.Count == 0) return null;
        if (!File.Exists(grammarPath) || !File.Exists(parserPath)) return null;
        var version = new PanGlossInvoker(parserPath).ReadExecutableVersion();
        if (version is null) return null;
        var parser = BatchInvocationEvidence.DigestFile(parserPath);
        var limits = new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit) { SecondPass = scope.SecondPass };
        bool Serves(BatchInvocationEvidence run) => StoredParseRules.HeaderRefusal(ReuseInvocationFacts.Of(run),
            parser, version, GrammarExportFormats.ForPath(grammarPath), scope.Collect, limits, null) is null;
        var usable = before.Where(header => header.Invocation is { } run && Serves(run)).ToArray();
        var baselineSource = usable.Length > 0 && File.Exists(baselinePath)
            ? BatchInvocationEvidence.DigestSource(baselinePath) : null;
        var sameBytes = usable.Where(header => header.Invocation!.SourceBytesSha256 == baselineSource)
            .Select(header => header.AssessmentId).ToArray();
        var otherSaves = usable.Where(header => header.Invocation!.SourceBytesSha256 != baselineSource)
            .GroupBy(header => SourceOf(header.Invocation!)).ToArray();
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

        var stored = new StoredParses(digest, earlier?.JobId, []);
        var unreadable = false;
        if (earlier is { } trial)
        {
            try
            {
                stored = new StoredParses(digest, trial.JobId,
                    Settled(JsonSerializer.Deserialize<string[]>(trial.AssessmentIds) ?? [], run =>
                        run.GrammarDigest == digest &&
                        run.GrammarDigestSemantics == PanGlossInterfaceVersions.GrammarDigestSemantics));
            }
            // A source that cannot be read gives nothing; the words are parsed, and every rerun does the same.
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                unreadable = true;
                unread = new HashSet<string>(wanted, StringComparer.Ordinal);
            }
        }
        var digests = 0;
        var digestTime = TimeSpan.Zero;
        // A Before record names no digest, so the parser names the source file it was parsed from.
        async Task OfferBefore(string path, IReadOnlyList<string> ids, bool earlierSave)
        {
            // Nothing is digested for a source that holds no word still wanted.
            if (Settled(ids, _ => true).Select(item => item.Item1.Word).FirstOrDefault() is not { } held) return;
            unread.Add(held);
            var started = Stopwatch.GetTimestamp();
            var same = await sourceDigest(path).ConfigureAwait(false) == digest;
            digests++;
            digestTime += Stopwatch.GetElapsedTime(started);
            if (!same) return;
            try { stored.AddFromBefore(Settled(ids, _ => true), earlierSave); }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                // The words are parsed instead.
            }
        }

        try
        {
            if (sameBytes.Length > 0) await OfferBefore(baselinePath, sameBytes, false).ConfigureAwait(false);
            foreach (var save in otherSaves)
                if (save.Key is { } source && Unchanged(source))
                    await OfferBefore(source.Path, save.Select(header => header.AssessmentId).ToArray(), true)
                        .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // A source that cannot be read gives nothing; the words are parsed.
        }
        stored.BatchRunsAnyway = !wanted.All(stored.Offers);
        return stored.Offered == 0 && !unreadable && digests == 0 ? null
            : new Found(earlier?.JobId, stored, unreadable) { Digests = digests, DigestTime = digestTime };
    }

    // The file a run's grammar came from, which is the imported snapshot when the parser read one.
    private static (string Path, string Sha256, bool Snapshot)? SourceOf(BatchInvocationEvidence run)
    {
        var snapshot = run.ImportedSnapshotPath is not null;
        var path = run.ImportedSnapshotPath ?? run.SourcePath;
        var sha = snapshot ? run.ImportedSnapshotSha256 : run.SourceBytesSha256;
        return path is null || sha is null ? null : (path, sha, snapshot);
    }

    // Retention may have released an earlier save's file; a changed one is not what was parsed.
    private static bool Unchanged((string Path, string Sha256, bool Snapshot) source)
    {
        try
        {
            return File.Exists(source.Path) && source.Sha256 == (source.Snapshot
                ? BatchInvocationEvidence.DigestFile(source.Path)
                : BatchInvocationEvidence.DigestSource(source.Path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
