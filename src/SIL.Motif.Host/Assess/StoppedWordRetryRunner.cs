using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// Runs again, serially and under a longer limit, the words a batch stopped at the per-word time limit, then
/// writes the retried rows over the stopped ones.
/// </summary>
/// <remarks>
/// The time limit is wall-clock inside PanGloss, so a loaded machine stops slow words that complete when run
/// unloaded, and each stopped word makes the correctness evidence incomplete. Only time-limit stops are
/// retried: a word that hit the parser work limit stopped for a reason the machine's load does not change.
/// A word that stops again under the longer limit keeps a stopped row, so a runaway search still blocks Apply.
/// </remarks>
internal static class StoppedWordRetryRunner
{
    internal sealed record Outcome(string Tsv, string Analyses, BatchInvocationEvidence Evidence,
        IReadOnlySet<int> RetriedIndices,
        IReadOnlyDictionary<string, PanGlossWordStatistics>? RetryStatistics);

    /// <summary>Returns the merged evidence, or null when there is nothing to retry or the retry could not be trusted.</summary>
    internal static async Task<Outcome?> RunAsync(
        IPanGlossInvoker invoker, IAssessorCachePathResolver paths, PanGlossRequest.Batch first,
        BatchInvocationEvidence evidence, string tsv, string analyses, Action<bool>? onAdmissionWait,
        CancellationToken cancellationToken, TrialLimits? secondPass = null)
    {
        if (evidence.AnalysesPath is null || evidence.AnalysesSha256 is null) return null;
        TimeSpan? retryTime;
        if (secondPass is null)
        {
            if (first.PerWordLimit is not { } limit) return null;
            retryTime = TimeSpan.FromMilliseconds(Math.Min(
                limit.TotalMilliseconds * StoppedWordRetry.Multiplier, int.MaxValue - 1));
        }
        else retryTime = secondPass.PerWordLimit;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // A second pass takes every work-capped or timed-out word; the time retry takes a few timed-out ones.
        var stopped = BatchTsvParser.Parse(tsv).Where(row => secondPass is null
                ? row.Outcome == WordOutcome.TimedOut
                : row.Outcome is WordOutcome.TimedOut or WordOutcome.Capped)
            .OrderBy(row => row.Index).ToArray();
        if (stopped.Length == 0) return null;
        var chosen = secondPass is null ? stopped.Take(StoppedWordRetry.MaxWords).ToArray() : stopped;
        var firstPassTsvSha256 = evidence.TsvSha256;
        var firstPassAnalysesSha256 = evidence.AnalysesSha256;
        var screenedIndices = new HashSet<int>();
        var firstPassKept = false;
        if (secondPass is not null)
        {
            // The screen's sound no settles a word as no parse; the rest are parsed again.
            var screen = await SecondPassScreener.RunAsync(invoker, paths, evidence.SourcePath,
                evidence.SourceBytesSha256, chosen.Select(row => (row.Index, row.Word)).ToArray(), secondPass, cancellationToken).ConfigureAwait(false);
            evidence = evidence with { SecondPassScreen = screen.Record };
            if (screen.Settled.Count > 0)
            {
                var noParse = SettledRows(screen.Settled);
                var screened = Merge(tsv, analyses, screen.Settled.Select(item => item.Index).ToArray(), noParse.Tsv, noParse.Analyses);
                if (screened is null)
                    throw new InvalidDataException("The screen's no-parse rows could not be merged into the first-pass files.");
                KeepFirstPass(evidence);
                firstPassKept = true;
                tsv = screened.Value.Tsv;
                analyses = screened.Value.Analyses;
                WriteFiles(evidence, tsv, analyses);
                evidence = evidence with
                {
                    TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath),
                    AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath),
                };
                screenedIndices = screen.Settled.Select(item => item.Index).ToHashSet();
                chosen = chosen.Where(row => !screenedIndices.Contains(row.Index)).ToArray();
            }
            if (chosen.Length == 0) return new Outcome(tsv, analyses, evidence, screenedIndices, null);
        }
        var retryLimitMs = retryTime is { } time ? (int)Math.Min(time.TotalMilliseconds, int.MaxValue - 1) : 0;
        var retryWords = chosen.Select(row => row.Word).ToArray();
        var retryDirectory = paths.DirectoryFor(Guid.NewGuid().ToString("N"));
        var retryStatsPath = first.StatsCachePath is null ? null : Path.Combine(retryDirectory, "retry-stats.sqlite");
        AssessmentArtifactLease? lease = null;
        try
        {
            var request = new PanGlossRequest.Batch(evidence.SourcePath, retryWords, retryTime, retryStatsPath,
                secondPass?.PerWordParserWorkLimit ?? first.PerWordParserWorkLimit, retryDirectory)
            {
                CollectAnalyses = true,
                ImportedSnapshot = first.ImportedSnapshot is { } snapshot && evidence.ImportedSnapshotPath is { } path
                    ? snapshot with { Path = path, TransferOwnership = false } : first.ImportedSnapshot,
                SharedArtifactDirectory = first.SharedArtifactDirectory,
                AllowMissingStatsCache = true,
                OnAdmissionWait = onAdmissionWait,
                ThreadCount = secondPass is null ? 1 : first.ThreadCount,
            };
            var outcome = await invoker.RunAsync(request, "assess:retry-stopped", cancellationToken)
                .ConfigureAwait(false);
            lease = (outcome as PanGlossOutcome.Completed)?.ArtifactLease;
            if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
            if (outcome is PanGlossOutcome.MemoryLimit or PanGlossOutcome.Refused
                { FailureCategory: JobFailureCategory.ParserKilled or JobFailureCategory.OutOfMemory })
                throw new AssessorUnavailableException(PanGlossAssessor.AssessorName, outcome.Message)
                {
                    ParserRefusal = outcome as PanGlossOutcome.Refused,
                    MemoryKill = (outcome as PanGlossOutcome.MemoryLimit)?.Kill,
                };
            if (outcome is not PanGlossOutcome.Completed { BatchEvidence: { } retry, MorphologyOutput: { } retryAnalyses } done)
                return Failed("the retry run did not complete: " + outcome.Message);
            if (retry.SourceBytesSha256 != evidence.SourceBytesSha256 ||
                retry.ExecutableBytesSha256 != evidence.ExecutableBytesSha256 ||
                retry.AnalysesPath is null || retry.AnalysesSha256 is null ||
                BatchInvocationEvidence.DigestFile(retry.TsvPath) != retry.TsvSha256 ||
                !BatchInvocationEvidence.TextMatchesDigest(done.Output, retry.TsvSha256) ||
                !BatchInvocationEvidence.TextMatchesDigest(done.StandardError, retry.StandardErrorSha256) ||
                !BatchInvocationEvidence.TextMatchesDigest(retryAnalyses, retry.AnalysesSha256))
                return Failed("the retry run's source, parser or retained files did not match the first pass");
            var retryRows = BatchTsvParser.Parse(done.Output);
            if (retryRows.Count != retryWords.Length || retryRows.Where((row, i) =>
                row.Index != i || row.Word != retryWords[i]).Any())
                return Failed("the retry run did not return one ordered row for every retried word");
            var retryStatistics = ReadRetryStatistics(retryStatsPath, retryWords);

            var merged = Merge(tsv, analyses, chosen.Select(row => row.Index).ToArray(), done.Output, retryAnalyses);
            if (merged is null) return Failed("the retry rows could not be merged into the first-pass files");
            var directory = Path.GetDirectoryName(evidence.TsvPath)!;
            var stderr = Path.Combine(directory, StoppedWordRetry.StandardErrorFileName);
            File.Copy(retry.StandardErrorPath, stderr, overwrite: true);
            if (BatchInvocationEvidence.DigestFile(stderr) != retry.StandardErrorSha256)
                return Failed("the retained retry diagnostics did not match the completed retry");
            if (!firstPassKept) KeepFirstPass(evidence);
            File.Copy(retry.TsvPath, Path.Combine(directory, "retry.tsv"), overwrite: true);
            File.Copy(retry.AnalysesPath, Path.Combine(directory, "retry-analyses.jsonl"), overwrite: true);
            WriteFiles(evidence, merged.Value.Tsv, merged.Value.Analyses);

            var recovered = retryRows.Count(row => row.Outcome is not (WordOutcome.TimedOut or WordOutcome.Capped or WordOutcome.MemoryCapped));
            var lines = stopped.Select(row =>
            {
                var position = Array.IndexOf(chosen, row);
                if (position < 0 && screenedIndices.Contains(row.Index))
                    return string.Join('\t', row.Index.ToString(CultureInfo.InvariantCulture), row.Word,
                        row.ElapsedMs.ToString(CultureInfo.InvariantCulture), "-", "screened");
                if (position < 0)
                    return string.Join('\t', row.Index.ToString(CultureInfo.InvariantCulture), row.Word,
                        row.ElapsedMs.ToString(CultureInfo.InvariantCulture), "-", "not-retried");
                var again = retryRows[position];
                return string.Join('\t', row.Index.ToString(CultureInfo.InvariantCulture), row.Word,
                    row.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                    again.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                    again.Outcome is WordOutcome.TimedOut or WordOutcome.Capped or WordOutcome.MemoryCapped ? "still-stopped" : "recovered");
            });
            var record = new StoppedWordRetry(retryLimitMs, stopped.Length, chosen.Length,
                recovered, chosen.Length - recovered, retry.InvocationId, firstPassTsvSha256,
                firstPassAnalysesSha256, retry.TsvSha256, retry.AnalysesSha256, string.Join('\n', lines))
            {
                RetryStandardErrorSha256 = retry.StandardErrorSha256,
                GrammarWarnings = BatchInvocationEvidence.ExtractWarnings(done.StandardError),
                SecondPassWorkLimit = secondPass?.PerWordParserWorkLimit,
                SecondPassSeconds = secondPass is null ? null : System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
            };
            return new Outcome(merged.Value.Tsv, merged.Value.Analyses, evidence with
            {
                TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath),
                AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath),
                StoppedWordRetry = record,
            }, chosen.Select(row => row.Index).Concat(screenedIndices).ToHashSet(), retryStatistics);
        }
        finally
        {
            lease?.Dispose();
        }

        // The stopped rows stay stopped; the record says a retry was tried and why it gave nothing.
        Outcome Failed(string reason)
        {
            var rows = stopped.Where(row => !screenedIndices.Contains(row.Index)).Select(row => string.Join('\t',
                row.Index.ToString(CultureInfo.InvariantCulture), row.Word, row.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                "-", "retry-failed"));
            return new Outcome(tsv, analyses, evidence with
            {
                StoppedWordRetry = new StoppedWordRetry(retryLimitMs, stopped.Length,
                    chosen.Length, 0, chosen.Length, string.Empty, string.Empty, string.Empty, string.Empty,
                    string.Empty, string.Join('\n', rows)) { Failure = reason,
                        SecondPassWorkLimit = secondPass?.PerWordParserWorkLimit,
                        SecondPassSeconds = secondPass is null ? null : System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds },
            }, screenedIndices, null);
        }
    }

    /// <summary>Keeps the first pass's TSV and morphology beside the files a later step rewrites.</summary>
    private static void KeepFirstPass(BatchInvocationEvidence evidence)
    {
        var directory = Path.GetDirectoryName(evidence.TsvPath)!;
        File.Copy(evidence.TsvPath, Path.Combine(directory, "first-pass.tsv"), overwrite: true);
        File.Copy(evidence.AnalysesPath!, Path.Combine(directory, "first-pass-analyses.jsonl"), overwrite: true);
    }

    private static void WriteFiles(BatchInvocationEvidence evidence, string tsv, string analyses)
    {
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(evidence.TsvPath, tsv, utf8);
        File.WriteAllText(evidence.AnalysesPath!, analyses, utf8);
    }

    /// <summary>The rows of words a sound screen "no" settled: finished, no reading, in the position order <see cref="Merge"/> reads.</summary>
    internal static (string Tsv, string Analyses) SettledRows(IReadOnlyList<(int Index, string Word)> settled) =>
        (string.Concat(settled.Select((item, at) => $"{at}\t{item.Word}\t0\tok\t-\n")),
         string.Concat(settled.Select((item, at) => JsonSerializer.Serialize(new
         {
             schema = ParseMorphEvidence.Schema, schemaVersion = ParseMorphEvidence.SchemaVersion, index = at, word = item.Word,
             elapsedMs = 0, capped = false, timedOut = false, invalidShape = false,
             analyses = Array.Empty<object>(), unavailable = Array.Empty<string>(),
         }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n")));

    private static IReadOnlyDictionary<string, PanGlossWordStatistics>? ReadRetryStatistics(
        string? cachePath, IReadOnlyCollection<string> words)
    {
        if (cachePath is null || !File.Exists(cachePath)) return null;
        try
        {
            return PanGlossBatchStatisticsReader.Read(cachePath, words, _ => 0, maxObjectTimingRows: 0).Words;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            UnauthorizedAccessException or SqliteException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Replaces the rows at <paramref name="indices"/> with the retry's rows, in retry order, keeping each original index.</summary>
    internal static (string Tsv, string Analyses)? Merge(
        string tsv, string analyses, IReadOnlyList<int> indices, string retryTsv, string retryAnalyses)
    {
        var position = new Dictionary<int, int>();
        for (var i = 0; i < indices.Count; i++) position[indices[i]] = i;
        var retryTsvRows = new Dictionary<int, string[]>();
        foreach (var raw in retryTsv.Split('\n'))
        {
            var columns = raw.TrimEnd('\r').Split('\t');
            if (columns.Length >= 5 && int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) &&
                int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                retryTsvRows[index] = columns;
        }
        var replaced = new HashSet<int>();
        var outTsv = new List<string>();
        foreach (var raw in tsv.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var columns = line.Split('\t');
            if (columns.Length >= 5 && int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) &&
                int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) &&
                position.TryGetValue(index, out var at))
            {
                if (!retryTsvRows.TryGetValue(at, out var row)) return null;
                row = (string[])row.Clone();
                row[0] = index.ToString(CultureInfo.InvariantCulture);
                line = string.Join('\t', row);
                replaced.Add(index);
            }
            outTsv.Add(line);
        }
        if (replaced.Count != indices.Count) return null;

        var retryLines = retryAnalyses.Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var lines = analyses.Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        foreach (var index in indices)
        {
            if (index < 0 || index >= lines.Length || position[index] >= retryLines.Length) return null;
            if (JsonNode.Parse(retryLines[position[index]]) is not JsonObject node) return null;
            node["index"] = index;
            lines[index] = node.ToJsonString(options);
        }
        return (string.Join('\n', outTsv), string.Join('\n', lines) + "\n");
    }
}
