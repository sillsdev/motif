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
/// Runs the second pass: parses again, under its limits, the words a batch stopped at a limit, then writes the new
/// rows over the stopped ones.
/// </summary>
/// <remarks>
/// A word stopped by time gets no second pass when that pass gives no more time than the first. A word that stops
/// again keeps a stopped row, so a runaway search still blocks Apply.
/// </remarks>
internal static class StoppedWordRetryRunner
{
    internal sealed record Outcome(BatchInvocationEvidence Evidence, IReadOnlySet<int> RetriedIndices)
    {
        /// <summary>The key this pass kept its words under, when it kept any.</summary>
        internal string? ResumeKey { get; init; }
    }

    /// <summary>Returns the merged evidence, or null when there is nothing to parse again or the run could not be trusted.</summary>
    internal static async Task<Outcome?> RunAsync(
        IPanGlossInvoker invoker, IAssessorCachePathResolver paths, PanGlossRequest.Batch first,
        BatchInvocationEvidence evidence, Action<bool>? onAdmissionWait,
        CancellationToken cancellationToken, TrialLimits? secondPass = null, Action<TrialWordProgress>? onProgress = null)
    {
        if (secondPass is null || evidence.AnalysesPath is null || evidence.AnalysesSha256 is null) return null;
        var retryTime = secondPass.PerWordLimit;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var takesTimedOut = retryTime != first.PerWordLimit;
        var stopped = BatchTsvParser.ReadFile(evidence.TsvPath!)
            .Where(row => row.Outcome == WordOutcome.Capped || takesTimedOut && row.Outcome == WordOutcome.TimedOut)
            .OrderBy(row => row.Index).ToArray();
        if (stopped.Length == 0) return null;
        var chosen = stopped;
        string? resumeKey = null;
        void KeepFirstPassIfStopped()
        {
            if (first.KeepStoppedRowsIn is not { } keepIn) return;
            var firstFolder = Path.GetDirectoryName(evidence.AnalysesPath);
            if (firstFolder is null) return;
            ParseResumeStore.Keep(keepIn, ParseResumeStore.Key(
                first.ImportedSnapshot?.SnapshotSha256 ?? evidence.SourceBytesSha256,
                evidence.ExecutableBytesSha256, first), firstFolder, first.Words, preferExisting: true,
                executableVersion: evidence.ExecutableVersion, executablePath: evidence.ExecutablePath,
                grammarWarnings: evidence.GrammarWarnings, warningsKnown: true);
        }
        var firstPassTsvSha256 = evidence.TsvSha256;
        var firstPassAnalysesSha256 = evidence.AnalysesSha256;
        var screenedIndices = new HashSet<int>();
        var retryLimitMs = retryTime is { } time ? (int)Math.Min(time.TotalMilliseconds, int.MaxValue - 1) : 0;
        var secondWork = secondPass.PerWordParserWorkLimit;
        void Tell(int completed) => onProgress?.Invoke(
            new TrialWordProgress(completed, stopped.Length, null)
            {
                SecondPass = true,
                PerWordLimitMs = retryTime is null ? null : retryLimitMs,
                PerWordParserWorkLimit = secondWork,
            });
        try
        {
        Tell(0);
        // The screen's sound no settles a word as no parse; the rest are parsed again.
        var screen = await SecondPassScreener.RunAsync(invoker, paths, evidence.SourcePath!,
            evidence.SourceBytesSha256, chosen.Select(row => (row.Index, row.Word)).ToArray(), secondPass,
            cancellationToken, onAdmissionWait).ConfigureAwait(false);
        if (screen.Settled.Count > 0)
        {
            var noParse = SettledRows(screen.Settled);
            var settledIndices = screen.Settled.Select(item => item.Index).ToArray();
            try
            {
                if (!MergeIntoFiles(evidence.TsvPath!, evidence.AnalysesPath!, settledIndices, noParse.Tsv, noParse.Analyses))
                    throw new InvalidDataException("The screen's no-parse rows could not be merged into the first-pass files.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Failed("the screen's rows could not be written: " + exception.Message);
            }
            evidence = evidence with
            {
                TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath!),
                AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!),
            };
            screenedIndices = screen.Settled.Select(item => item.Index).ToHashSet();
            chosen = chosen.Where(row => !screenedIndices.Contains(row.Index)).ToArray();
        }
        evidence = evidence with { SecondPassScreen = screen.Record };
        if (chosen.Length == 0) return new Outcome(evidence, screenedIndices);
        var retryWords = chosen.Select(row => row.Word).ToArray();
        var retryDirectory = paths.DirectoryFor(Guid.NewGuid().ToString("N"));
        AssessmentArtifactLease? lease = null;
        try
        {
            var request = new PanGlossRequest.Batch(evidence.SourcePath!, retryWords, retryTime,
                secondPass.PerWordParserWorkLimit, retryDirectory)
            {
                CollectAnalyses = true,
                ScreenFirst = first.ScreenFirst,
                StreamOutputs = true,
                Discarded = first.Discarded,
                ImportedSnapshot = first.ImportedSnapshot is { } snapshot
                    ? (snapshot.Ephemeral ? snapshot with { TransferOwnership = false }
                        : evidence.ImportedSnapshotPath is { } path ? snapshot with { Path = path, TransferOwnership = false } : first.ImportedSnapshot)
                    : null,
                SharedArtifactDirectory = first.SharedArtifactDirectory,
                KeepStoppedRowsIn = first.KeepStoppedRowsIn,
                OnSharedArtifactPublished = first.OnSharedArtifactPublished,
                OnAdmissionWait = onAdmissionWait,
                ThreadCount = first.ThreadCount,
            };
            // Words an earlier, stopped second pass finished are not parsed again.
            IReadOnlyDictionary<string, ResumedParse> resumed = new Dictionary<string, ResumedParse>();
            if (first.KeepStoppedRowsIn is { } keptIn)
            {
                resumeKey = ParseResumeStore.Key(first.ImportedSnapshot?.SnapshotSha256 ?? evidence.SourceBytesSha256,
                    evidence.ExecutableBytesSha256, request);
                resumed = ParseResumeStore.TryLoad(keptIn, resumeKey, retryWords).Rows;
            }
            var remaining = retryWords.Where(word => !resumed.ContainsKey(word)).ToArray();
            var doneBefore = stopped.Length - remaining.Length;
            Tell(doneBefore);
            BatchInvocationEvidence retry;
            var retryStandardError = string.Empty;
            if (remaining.Length == 0)
            {
                retry = EmptyRetry(retryDirectory, evidence);
            }
            else
            {
                request = request with
                {
                    Words = remaining,
                    OnProgress = onProgress is null ? null : parsed => Tell(doneBefore + parsed.Completed),
                };
                var outcome = await invoker.RunAsync(request, "assess:retry-stopped", cancellationToken)
                    .ConfigureAwait(false);
                lease = (outcome as PanGlossOutcome.Completed)?.ArtifactLease;
                if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
                // A busy slot fails the run; recorded as a failed retry, the words would stay stopped for good.
                if (outcome is PanGlossOutcome.Unavailable { SlotsBusy: true })
                    throw new AssessorUnavailableException(PanGlossAssessor.AssessorName, outcome.Message)
                        { SlotsBusyDetail = outcome.Message };
                if (outcome is PanGlossOutcome.MemoryLimit or PanGlossOutcome.Refused
                    { FailureCategory: JobFailureCategory.ParserKilled or JobFailureCategory.OutOfMemory } or
                    PanGlossOutcome.Incomplete { WordsUnparsed: true })
                    throw new AssessorUnavailableException(PanGlossAssessor.AssessorName, outcome.Message)
                    {
                        ParserRefusal = outcome as PanGlossOutcome.Refused,
                        MemoryKill = (outcome as PanGlossOutcome.MemoryLimit)?.Kill,
                    };
                if (outcome is not PanGlossOutcome.Completed { BatchEvidence: { } ran } done ||
                    ran.AnalysesPath is null || ran.AnalysesSha256 is null)
                    return Failed("the retry run did not complete: " + outcome.Message);
                retry = ran;
                retryStandardError = done.StandardError;
                if (BatchInvocationEvidence.DigestFile(retry.TsvPath!) != retry.TsvSha256 ||
                    BatchInvocationEvidence.DigestFile(retry.AnalysesPath!) != retry.AnalysesSha256 ||
                    (!string.IsNullOrEmpty(done.Output) && !BatchInvocationEvidence.TextMatchesDigest(done.Output, retry.TsvSha256)) ||
                    !BatchInvocationEvidence.TextMatchesDigest(done.StandardError, retry.StandardErrorSha256) ||
                    (done.MorphologyOutput is not null && !BatchInvocationEvidence.TextMatchesDigest(done.MorphologyOutput, retry.AnalysesSha256!)))
                    return Failed("the retry run's retained files did not match the run");
            }
            if (resumed.Count > 0)
            {
                PanGlossAssessor.MergeResumedIntoFiles(retry.TsvPath!, retry.AnalysesPath!, null, retryWords, remaining, resumed);
                retry = retry with
                {
                    TsvSha256 = BatchInvocationEvidence.DigestFile(retry.TsvPath!),
                    AnalysesSha256 = BatchInvocationEvidence.DigestFile(retry.AnalysesPath!),
                };
            }
            if (retry.SourceBytesSha256 != evidence.SourceBytesSha256 ||
                retry.ExecutableBytesSha256 != evidence.ExecutableBytesSha256)
                return Failed("the retry run's source or parser did not match the first pass");
            var retryRows = BatchTsvParser.ReadFile(retry.TsvPath!).ToArray();
            if (retryRows.Length != retryWords.Length || retryRows.Where((row, i) =>
                row.Index != i || row.Word != retryWords[i]).Any())
                return Failed("the retry run did not return one ordered row for every retried word");
            // The first pass is finished: a write that fails here leaves it as it is, with its words stopped.
            try
            {
                var directory = Path.GetDirectoryName(evidence.TsvPath!)!;
                var stderr = Path.Combine(directory, StoppedWordRetry.StandardErrorFileName);
                File.Copy(retry.StandardErrorPath!, stderr, overwrite: true);
                if (BatchInvocationEvidence.DigestFile(stderr) != retry.StandardErrorSha256)
                    return Failed("the retained retry diagnostics did not match the completed retry");
                if (!MergeFilesIntoTargets(evidence.TsvPath!, evidence.AnalysesPath!, chosen.Select(row => row.Index).ToArray(),
                    retry.TsvPath!, retry.AnalysesPath!))
                    return Failed("the retry rows could not be merged into the first-pass files");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Failed("the retry rows could not be written: " + exception.Message);
            }

            var recovered = retryRows.Count(row => row.Outcome is not (WordOutcome.TimedOut or WordOutcome.Capped or WordOutcome.MemoryCapped));
            var lines = stopped.Select(row =>
            {
                var position = Array.IndexOf(chosen, row);
                if (position < 0)
                    return string.Join('\t', row.Index.ToString(CultureInfo.InvariantCulture), row.Word,
                        row.ElapsedMs.ToString(CultureInfo.InvariantCulture), "-", "screened");
                var again = retryRows[position];
                return string.Join('\t', row.Index.ToString(CultureInfo.InvariantCulture), row.Word,
                    row.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                    again.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                    again.Outcome is WordOutcome.TimedOut or WordOutcome.Capped or WordOutcome.MemoryCapped ? "still-stopped" : "recovered");
            });
            var record = new StoppedWordRetry(retryLimitMs, stopped.Length, chosen.Length,
                recovered, chosen.Length - recovered, retry.InvocationId, firstPassTsvSha256,
                firstPassAnalysesSha256, retry.TsvSha256, retry.AnalysesSha256!, string.Join('\n', lines))
            {
                RetryStandardErrorSha256 = retry.StandardErrorSha256,
                GrammarWarnings = BatchInvocationEvidence.ExtractWarnings(retryStandardError),
                SecondPassWorkLimit = secondPass.PerWordParserWorkLimit,
                SecondPassSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
            };
            return new Outcome(evidence with
            {
                TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath!),
                AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!),
                StoppedWordRetry = record,
            }, chosen.Select(row => row.Index).Concat(screenedIndices).ToHashSet()) { ResumeKey = resumeKey };
        }
        finally
        {
            lease?.Dispose();
        }
        }
        catch
        {
            KeepFirstPassIfStopped();
            throw;
        }

        // The stopped rows stay stopped; the record says a retry was tried and why it gave nothing.
        Outcome Failed(string reason)
        {
            var rows = stopped.Where(row => !screenedIndices.Contains(row.Index)).Select(row => string.Join('\t',
                row.Index.ToString(CultureInfo.InvariantCulture), row.Word, row.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                "-", "retry-failed"));
            return new Outcome(evidence with
            {
                StoppedWordRetry = new StoppedWordRetry(retryLimitMs, stopped.Length,
                    chosen.Length, 0, chosen.Length, string.Empty, string.Empty, string.Empty, string.Empty,
                    string.Empty, string.Join('\n', rows)) { Failure = reason,
                        SecondPassWorkLimit = secondPass.PerWordParserWorkLimit,
                        SecondPassSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds },
            }, screenedIndices);
        }
    }

    // What a retry run would have left had it parsed nothing, for a pass whose every word was already kept.
    private static BatchInvocationEvidence EmptyRetry(string directory, BatchInvocationEvidence evidence)
    {
        Directory.CreateDirectory(directory);
        var tsv = Path.Combine(directory, "out.tsv");
        var analyses = Path.Combine(directory, "analyses.jsonl");
        var standardError = Path.Combine(directory, "stderr.txt");
        File.WriteAllText(tsv, string.Empty);
        File.WriteAllText(analyses, string.Empty);
        File.WriteAllText(standardError, string.Empty);
        return evidence with
        {
            InvocationId = Path.GetFileName(directory),
            TsvPath = tsv,
            TsvSha256 = BatchInvocationEvidence.DigestFile(tsv),
            AnalysesPath = analyses,
            AnalysesSha256 = BatchInvocationEvidence.DigestFile(analyses),
            StandardErrorPath = standardError,
            StandardErrorSha256 = BatchInvocationEvidence.DigestFile(standardError),
        };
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

    private static bool MergeIntoFiles(
        string tsvPath, string analysesPath, IReadOnlyList<int> indices, string retryTsv, string retryAnalyses)
    {
        using var retryTsvReader = new StringReader(retryTsv);
        using var retryAnalysesReader = new StringReader(retryAnalyses);
        return MergeFilesCore(tsvPath, analysesPath, indices, retryTsvReader, retryAnalysesReader, null);
    }

    private static bool MergeFilesIntoTargets(
        string tsvPath, string analysesPath, IReadOnlyList<int> indices, string retryTsvPath, string retryAnalysesPath)
    {
        using var retryTsvReader = new StreamReader(retryTsvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var retryAnalysesReader = new StreamReader(retryAnalysesPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return MergeFilesCore(tsvPath, analysesPath, indices, retryTsvReader, retryAnalysesReader, null);
    }

    private static bool MergeFilesCore(
        string tsvPath, string analysesPath, IReadOnlyList<int> indices, TextReader retryTsvReader, TextReader retryAnalysesReader,
        Action? beforeOverwrite)
    {
        var utf8 = new UTF8Encoding(false);
        var tsvTemp = tsvPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var analysesTemp = analysesPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var tsvReader = new StreamReader(tsvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            using (var analysesReader = new StreamReader(analysesPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            using (var tsvWriter = new StreamWriter(tsvTemp, append: false, utf8) { NewLine = "\n" })
            using (var analysesWriter = new StreamWriter(analysesTemp, append: false, utf8) { NewLine = "\n" })
            {
                if (!MergeStreams(EnumerateReaderLines(tsvReader), EnumerateReaderLines(analysesReader), indices,
                    EnumerateReaderLines(retryTsvReader), EnumerateReaderLines(retryAnalysesReader),
                    tsvWriter, analysesWriter, trailingNewline: true))
                    return false;
            }
            beforeOverwrite?.Invoke();
            File.Move(tsvTemp, tsvPath, overwrite: true);
            File.Move(analysesTemp, analysesPath, overwrite: true);
            return true;
        }
        finally
        {
            try { if (File.Exists(tsvTemp)) File.Delete(tsvTemp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try { if (File.Exists(analysesTemp)) File.Delete(analysesTemp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Replaces the rows at <paramref name="indices"/> with the retry's rows, in retry order, keeping each original index.</summary>
    internal static (string Tsv, string Analyses)? Merge(
        string tsv, string analyses, IReadOnlyList<int> indices, string retryTsv, string retryAnalyses)
    {
        using var tsvWriter = new StringWriter { NewLine = "\n" };
        using var analysesWriter = new StringWriter { NewLine = "\n" };
        if (!MergeStreams(EnumerateStringLines(tsv), EnumerateStringLines(analyses), indices,
            EnumerateStringLines(retryTsv), EnumerateStringLines(retryAnalyses),
            tsvWriter, analysesWriter, trailingNewline: tsv.EndsWith('\n')))
            return null;
        return (tsvWriter.ToString(), analysesWriter.ToString());
    }

    private static bool MergeStreams(
        IEnumerable<string> tsvLines, IEnumerable<string> analysesLines, IReadOnlyList<int> indices,
        IEnumerable<string> retryTsvLines, IEnumerable<string> retryAnalysesLines,
        TextWriter outTsv, TextWriter outAnalyses, bool trailingNewline)
    {
        var position = new Dictionary<int, int>(indices.Count);
        for (var i = 0; i < indices.Count; i++) position[indices[i]] = i;
        var retryTsvRows = new Dictionary<int, string[]>();
        foreach (var raw in retryTsvLines)
        {
            var columns = raw.TrimEnd('\r').Split('\t');
            if (columns.Length >= 5 && int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) &&
                int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                retryTsvRows[index] = columns;
        }
        var replaced = new HashSet<int>();
        var firstTsv = true;
        foreach (var raw in tsvLines)
        {
            var line = raw.TrimEnd('\r');
            var columns = line.Split('\t');
            if (columns.Length >= 5 && int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) &&
                int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) &&
                position.TryGetValue(index, out var at))
            {
                if (!retryTsvRows.TryGetValue(at, out var row)) return false;
                row = (string[])row.Clone();
                row[0] = index.ToString(CultureInfo.InvariantCulture);
                line = string.Join('\t', row);
                replaced.Add(index);
            }
            if (!firstTsv) outTsv.Write('\n');
            outTsv.Write(line);
            firstTsv = false;
        }
        if (trailingNewline && !firstTsv) outTsv.Write('\n');
        if (replaced.Count != indices.Count) return false;

        var retryLines = new List<string>();
        foreach (var raw in retryAnalysesLines)
            if (!string.IsNullOrWhiteSpace(raw)) retryLines.Add(raw);
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var replacements = new Dictionary<int, string>(indices.Count);
        foreach (var index in indices)
        {
            if (index < 0 || position[index] >= retryLines.Count) return false;
            if (JsonNode.Parse(retryLines[position[index]]) is not JsonObject node) return false;
            node["index"] = index;
            replacements[index] = node.ToJsonString(options);
        }

        var lineIndex = 0;
        var replacedAnalyses = 0;
        foreach (var raw in analysesLines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (replacements.TryGetValue(lineIndex, out var replacement))
            {
                outAnalyses.Write(replacement);
                replacedAnalyses++;
            }
            else
            {
                outAnalyses.Write(raw.TrimEnd('\r'));
            }
            outAnalyses.Write('\n');
            lineIndex++;
        }
        return replacedAnalyses == indices.Count;
    }

    private static IEnumerable<string> EnumerateStringLines(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            if (nl < 0)
            {
                yield return text[start..];
                yield break;
            }
            yield return text[start..nl];
            start = nl + 1;
        }
    }

    private static IEnumerable<string> EnumerateReaderLines(TextReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }
}
