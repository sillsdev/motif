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
/// The words a repeated Trial takes from the same Proposal's latest completed Trial, when the candidate is the same
/// grammar under the same parser and limits.
/// </summary>
internal static class EarlierTrialParses
{
    /// <param name="Parses">Null when the source's words could not be read.</param>
    internal sealed record Found(string JobId, StoredParses? Parses);

    /// <summary>Null when nothing qualifies, which includes a candidate the parser cannot name by digest.</summary>
    /// <param name="wanted">The words this Trial parses; no other stored row is read.</param>
    internal static async Task<Found?> FindAsync(MotifDatabase database, string jobId, string proposalId,
        AssessmentScope.Words scope, IReadOnlySet<string> wanted, string grammarPath, string parserPath,
        Func<Task<string?>> grammarDigest,
        CancellationToken cancellationToken)
    {
        if (LatestCompleted(database, jobId, proposalId) is not { } earlier) return null;
        if (!File.Exists(grammarPath) || !File.Exists(parserPath)) return null;
        if (await grammarDigest().ConfigureAwait(false) is not { } digest) return null;
        var version = new PanGlossInvoker(parserPath).ReadExecutableVersion();
        if (version is null) return null;
        var parser = BatchInvocationEvidence.DigestFile(parserPath);
        var limits = new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit) { SecondPass = scope.SecondPass };
        var assessments = new AssessmentRepository(database);
        var unread = new HashSet<string>(wanted, StringComparer.Ordinal);
        IEnumerable<(AssessedWord, BatchInvocationEvidence)> Settled()
        {
            foreach (var id in JsonSerializer.Deserialize<string[]>(earlier.AssessmentIds) ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (assessments.GetHeader(id)?.Invocation is not { } run ||
                    run.GrammarDigest != digest ||
                    run.GrammarDigestSemantics != PanGlossInterfaceVersions.GrammarDigestSemantics ||
                    StoredParseRules.HeaderRefusal(ReuseInvocationFacts.Of(run), parser, version,
                        GrammarExportFormats.ForPath(grammarPath), scope.Collect, limits, null) is not null)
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
        try
        {
            var stored = new StoredParses(digest, earlier.JobId, Settled());
            stored.BatchRunsAnyway = !wanted.All(stored.Offers);
            return stored.Offered == 0 ? null : new Found(earlier.JobId, stored);
        }
        // A source that cannot be read gives nothing; the words are parsed, and every rerun does the same.
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return new Found(earlier.JobId, null);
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
              AND CASE WHEN json_valid(ResultJson) AND json_valid(InputJson)
                        AND json_valid(json_extract(InputJson, '$.proposalJson'))
                  THEN json_extract(json_extract(InputJson, '$.proposalJson'), '$.proposalId') = $proposal
                       AND json_type(ResultJson, '$.assessmentIds') = 'array' END
            ORDER BY CreatedUtc DESC, JobId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$job", jobId);
        command.Parameters.AddWithValue("$proposal", proposalId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }
}
